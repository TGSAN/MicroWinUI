using Microsoft.Graphics.Canvas;
using MicroWinUI.Capture;
using MicroWinUI.Imaging;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 无 UI 依赖的共享文档编辑会话（独立图片编辑器与跨屏截图编辑器共用）。
    /// 统一管理干笔迹、矢量标注、全局递增 ZOrder、橡皮擦同步、裁剪平移、撤销/还原历史与子区域导出。
    /// </summary>
    public sealed class EditorDocumentSession
    {
        public InkStrokeContainer DryStrokeContainer { get; } = new InkStrokeContainer();
        public List<long> DryStrokeZOrders { get; } = new List<long>();
        public List<VectorAnnotation> VectorAnnotations { get; } = new List<VectorAnnotation>();
        public UndoHistoryManager<EditorStateSnapshot> UndoHistory { get; }

        public long NextLayerZOrder { get; private set; } = 1;
        public long DryStrokesVersion { get; private set; } = 0;
        public Guid? EditingAnnotationId { get; set; } = null;
        public ImagePixelSnapshot CurrentPixelSnapshot { get; set; } = null;

        public EditorDocumentSession(int maxUndoCapacity = 50)
        {
            UndoHistory = new UndoHistoryManager<EditorStateSnapshot>(maxUndoCapacity);
        }

        public long AllocateNextZOrder()
        {
            return NextLayerZOrder++;
        }

        public void BumpDryStrokesVersion()
        {
            DryStrokesVersion++;
        }

        public void ClearAllContent()
        {
            DryStrokeContainer.Clear();
            DryStrokeZOrders.Clear();
            VectorAnnotations.Clear();
            EditingAnnotationId = null;
            NextLayerZOrder = 1;
            DryStrokesVersion++;
        }

        public void ResetForDocument(LoadedImageDocument doc, double logicalW, double logicalH, string actionName = "打开图像")
        {
            ClearAllContent();
            CurrentPixelSnapshot = null;
            if (doc != null)
            {
                UndoHistory.Reset(CaptureSnapshot(doc, logicalW, logicalH, actionName));
            }
            else
            {
                UndoHistory.Clear();
            }
        }

        public void AddDryStrokes(IReadOnlyList<InkStroke> strokes, IReadOnlyList<long> explicitZOrders = null)
        {
            if (strokes == null || strokes.Count == 0)
                return;

            var validStrokes = new List<InkStroke>(strokes.Count);
            bool hasExplicit = explicitZOrders != null && explicitZOrders.Count == strokes.Count;
            for (int i = 0; i < strokes.Count; i++)
            {
                if (strokes[i] == null) continue;
                validStrokes.Add(strokes[i]);
                DryStrokeZOrders.Add(hasExplicit ? explicitZOrders[i] : AllocateNextZOrder());
            }

            if (validStrokes.Count > 0)
            {
                DryStrokeContainer.AddStrokes(validStrokes);
                SyncDryStrokeZOrdersLength();
                RecalculateNextLayerZOrder();
                DryStrokesVersion++;
            }
        }

        public void LoadAnnotations(IReadOnlyList<VectorAnnotation> annotations, bool preserveIds = true)
        {
            VectorAnnotations.Clear();
            if (annotations != null && annotations.Count > 0)
            {
                for (int i = 0; i < annotations.Count; i++)
                {
                    if (annotations[i] != null)
                    {
                        VectorAnnotations.Add(annotations[i].Clone(preserveId: preserveIds));
                    }
                }
            }
            RecalculateNextLayerZOrder();
        }

        public void SyncDryStrokeZOrdersLength()
        {
            int strokeCount = DryStrokeContainer.GetStrokes().Count;
            if (DryStrokeZOrders.Count > strokeCount)
            {
                DryStrokeZOrders.RemoveRange(strokeCount, DryStrokeZOrders.Count - strokeCount);
            }
            else
            {
                while (DryStrokeZOrders.Count < strokeCount)
                {
                    DryStrokeZOrders.Add(AllocateNextZOrder());
                }
            }
        }

        public void RecalculateNextLayerZOrder()
        {
            long maxZ = 0;
            for (int i = 0; i < DryStrokeZOrders.Count; i++)
            {
                if (DryStrokeZOrders[i] > maxZ)
                    maxZ = DryStrokeZOrders[i];
            }
            for (int i = 0; i < VectorAnnotations.Count; i++)
            {
                if (VectorAnnotations[i] != null && VectorAnnotations[i].ZOrder > maxZ)
                    maxZ = VectorAnnotations[i].ZOrder;
            }
            NextLayerZOrder = maxZ + 1;
        }

        /// <summary>
        /// 按线段擦除干笔迹并精确同步删除对应 ZOrder
        /// </summary>
        public bool EraseDryStrokesWithLine(Point p0, Point p1)
        {
            DryStrokeContainer.SelectWithLine(p0, p1);
            var selectedStrokes = DryStrokeContainer.GetStrokes();
            var selectedIndices = new List<int>();
            for (int i = 0; i < selectedStrokes.Count; i++)
            {
                if (selectedStrokes[i].Selected)
                {
                    selectedIndices.Add(i);
                }
            }

            var deletedRect = DryStrokeContainer.DeleteSelected();
            if (selectedIndices.Count > 0 || (!deletedRect.IsEmpty && (deletedRect.Width > 0 || deletedRect.Height > 0)))
            {
                for (int i = selectedIndices.Count - 1; i >= 0; i--)
                {
                    int idx = selectedIndices[i];
                    if (idx >= 0 && idx < DryStrokeZOrders.Count)
                    {
                        DryStrokeZOrders.RemoveAt(idx);
                    }
                }
                SyncDryStrokeZOrdersLength();
                DryStrokesVersion++;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 按线段擦除矢量标注（图像像素坐标）
        /// </summary>
        public bool EraseAnnotationsWithSegment(Point px0, Point px1, double tolerancePx)
        {
            bool changed = false;
            for (int i = VectorAnnotations.Count - 1; i >= 0; i--)
            {
                if (VectorAnnotations[i].IntersectsSegment(px0, px1, tolerancePx))
                {
                    VectorAnnotations.RemoveAt(i);
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>
        /// 裁切后同步平移全部笔迹与矢量标注，移除完全落在画布外的标注
        /// </summary>
        public void TranslateAllAfterCrop(double dxPx, double dyPx, double dxInk, double dyInk, int newPixelW, int newPixelH)
        {
            var strokes = DryStrokeContainer.GetStrokes();
            if (strokes.Count > 0)
            {
                var translation = Matrix3x2.CreateTranslation((float)dxInk, (float)dyInk);
                for (int i = 0; i < strokes.Count; i++)
                {
                    strokes[i].PointTransform = Matrix3x2.Multiply(strokes[i].PointTransform, translation);
                }
                DryStrokesVersion++;
            }

            for (int i = VectorAnnotations.Count - 1; i >= 0; i--)
            {
                VectorAnnotations[i].Translate(dxPx, dyPx);
                if (!VectorAnnotations[i].IntersectsImageBounds(newPixelW, newPixelH))
                {
                    VectorAnnotations.RemoveAt(i);
                }
            }
        }

        public ImagePixelSnapshot GetOrCreatePixelSnapshot(LoadedImageDocument doc)
        {
            if (doc == null) return null;
            if (CurrentPixelSnapshot == null ||
                !ReferenceEquals(CurrentPixelSnapshot.WorkingLinearRgba, doc.WorkingLinearRgba) ||
                !ReferenceEquals(CurrentPixelSnapshot.OriginalSdrBaseLinearRgba, doc.OriginalSdrBaseLinearRgba) ||
                CurrentPixelSnapshot.PixelWidth != doc.PixelWidth ||
                CurrentPixelSnapshot.PixelHeight != doc.PixelHeight)
            {
                CurrentPixelSnapshot = new ImagePixelSnapshot(
                    doc.PixelWidth,
                    doc.PixelHeight,
                    doc.WorkingLinearRgba,
                    doc.OriginalSdrBaseLinearRgba);
            }
            return CurrentPixelSnapshot;
        }

        public EditorStateSnapshot CaptureSnapshot(LoadedImageDocument doc, double logicalW, double logicalH, string actionName)
        {
            if (doc == null) return null;
            SyncDryStrokeZOrdersLength();
            return new EditorStateSnapshot(
                GetOrCreatePixelSnapshot(doc),
                logicalW,
                logicalH,
                DryStrokeContainer.GetStrokes(),
                VectorAnnotations,
                doc.SdrLayerSettings,
                actionName,
                DryStrokeZOrders);
        }

        public void PushUndoSnapshot(LoadedImageDocument doc, double logicalW, double logicalH, string actionName)
        {
            var snap = CaptureSnapshot(doc, logicalW, logicalH, actionName);
            if (snap != null)
            {
                UndoHistory.Push(snap);
            }
        }

        /// <summary>
        /// 从当前快照恢复笔迹、ZOrder、矢量标注与 SDR 层参数；若包含像素变更则一并恢复 doc 像素。
        /// 返回是否发生了图像像素尺寸/内容变更，以及是否发生了 SDR 层参数变更。
        /// </summary>
        public void RestoreSnapshot(
            EditorStateSnapshot snap,
            LoadedImageDocument doc,
            double targetLogicalW,
            double targetLogicalH,
            CanvasDevice device,
            out bool pixelsChanged,
            out bool sdrSettingsChanged,
            Func<(double W, double H)> getUpdatedLogicalSize = null)
        {
            pixelsChanged = false;
            sdrSettingsChanged = false;
            if (snap == null) return;

            EditingAnnotationId = null;
            DryStrokeContainer.Clear();
            DryStrokeZOrders.Clear();

            if (doc != null && snap.Pixels != null)
            {
                pixelsChanged =
                    !ReferenceEquals(doc.WorkingLinearRgba, snap.Pixels.WorkingLinearRgba) ||
                    !ReferenceEquals(doc.OriginalSdrBaseLinearRgba, snap.Pixels.OriginalSdrBaseLinearRgba) ||
                    doc.PixelWidth != snap.Pixels.PixelWidth ||
                    doc.PixelHeight != snap.Pixels.PixelHeight;

                if (pixelsChanged)
                {
                    doc.UpdateWorkingPixels(
                        snap.Pixels.WorkingLinearRgba,
                        snap.Pixels.PixelWidth,
                        snap.Pixels.PixelHeight,
                        device);
                    doc.SetOriginalSdrBase(snap.Pixels.OriginalSdrBaseLinearRgba);
                    CurrentPixelSnapshot = snap.Pixels;
                }
            }

            double curW = targetLogicalW;
            double curH = targetLogicalH;
            if (pixelsChanged && getUpdatedLogicalSize != null)
            {
                var updated = getUpdatedLogicalSize();
                curW = updated.W;
                curH = updated.H;
            }

            if (snap.Strokes != null && snap.Strokes.Count > 0)
            {
                bool needScale = snap.InkLogicalWidth > 0 && snap.InkLogicalHeight > 0 &&
                                 curW > 0 && curH > 0 &&
                                 (Math.Abs(curW - snap.InkLogicalWidth) > 0.5 || Math.Abs(curH - snap.InkLogicalHeight) > 0.5);
                var scaleMat = needScale
                    ? Matrix3x2.CreateScale((float)(curW / snap.InkLogicalWidth), (float)(curH / snap.InkLogicalHeight))
                    : Matrix3x2.Identity;

                var restoredStrokes = new List<InkStroke>(snap.Strokes.Count);
                bool hasSavedZ = snap.StrokeZOrders != null && snap.StrokeZOrders.Count == snap.Strokes.Count;
                for (int i = 0; i < snap.Strokes.Count; i++)
                {
                    var clone = snap.Strokes[i].Clone();
                    if (needScale)
                    {
                        clone.PointTransform = Matrix3x2.Multiply(clone.PointTransform, scaleMat);
                    }
                    restoredStrokes.Add(clone);
                    DryStrokeZOrders.Add(hasSavedZ ? snap.StrokeZOrders[i] : (i + 1));
                }
                DryStrokeContainer.AddStrokes(restoredStrokes);
            }
            DryStrokesVersion++;

            VectorAnnotations.Clear();
            if (snap.Annotations != null && snap.Annotations.Count > 0)
            {
                for (int i = 0; i < snap.Annotations.Count; i++)
                {
                    VectorAnnotations.Add(snap.Annotations[i].Clone(preserveId: true));
                }
            }
            RecalculateNextLayerZOrder();

            if (doc != null && !EditorStateSnapshot.AreSdrLayerSettingsEqual(doc.SdrLayerSettings, snap.SdrLayerSettings))
            {
                doc.SdrLayerSettings = EditorStateSnapshot.CloneSdrLayerSettings(snap.SdrLayerSettings);
                sdrSettingsChanged = true;
            }
        }

        /// <summary>
        /// 从全虚拟桌面大图会话按物理像素矩形切割导出独立 LoadedImageDocument 及对应平移后的笔迹/ZOrder/矢量标注。
        /// 假定当前会话中的笔迹与矢量标注均以全大图物理像素坐标系存储（1:1）。
        /// </summary>
        public LoadedImageDocument ExportSubRegion(
            LoadedImageDocument fullDoc,
            Rect cropPx,
            bool isPureSdrRegion,
            CanvasDevice device,
            out List<InkStroke> outStrokes,
            out List<long> outZOrders,
            out List<VectorAnnotation> outAnnotations,
            bool createGpuBitmap = true,
            CrossScreenNormalizationPlan normalizationPlan = null)
        {
            if (fullDoc == null) throw new ArgumentNullException(nameof(fullDoc));

            int srcW = fullDoc.PixelWidth;
            int srcH = fullDoc.PixelHeight;
            int x = Math.Max(0, Math.Min(srcW - 1, (int)Math.Round(cropPx.X)));
            int y = Math.Max(0, Math.Min(srcH - 1, (int)Math.Round(cropPx.Y)));
            int w = Math.Max(1, Math.Min(srcW - x, (int)Math.Round(cropPx.Width)));
            int h = Math.Max(1, Math.Min(srcH - y, (int)Math.Round(cropPx.Height)));

            float[] src = fullDoc.WorkingLinearRgba;
            float[] dst = new float[w * h * 4];
            int rowFloats = w * 4;
            for (int row = 0; row < h; row++)
            {
                int srcOff = ((y + row) * srcW + x) * 4;
                int dstOff = row * rowFloats;
                Buffer.BlockCopy(src, srcOff * sizeof(float), dst, dstOff * sizeof(float), rowFloats * sizeof(float));
            }

            return BuildSubRegionDocumentAndTranslate(
                dst,
                x, y, w, h,
                fullDoc.OriginalSdrBaseLinearRgba,
                srcW, srcH,
                isPureSdrRegion,
                device,
                out outStrokes,
                out outZOrders,
                out outAnnotations,
                createGpuBitmap,
                normalizationPlan);
        }

        /// <summary>
        /// 直接从紧凑 FP16 预乘缓冲按物理像素矩形解包导出独立 LoadedImageDocument，避免整屏解包分配。
        /// </summary>
        public LoadedImageDocument ExportSubRegionFromFp16(
            byte[] fullFp16Bytes,
            int srcW,
            int srcH,
            Rect cropPx,
            bool isPureSdrRegion,
            CanvasDevice device,
            out List<InkStroke> outStrokes,
            out List<long> outZOrders,
            out List<VectorAnnotation> outAnnotations,
            bool createGpuBitmap = true,
            CrossScreenNormalizationPlan normalizationPlan = null)
        {
            if (fullFp16Bytes == null) throw new ArgumentNullException(nameof(fullFp16Bytes));
            if (srcW <= 0 || srcH <= 0) throw new ArgumentOutOfRangeException(nameof(srcW));

            int x = Math.Max(0, Math.Min(srcW - 1, (int)Math.Round(cropPx.X)));
            int y = Math.Max(0, Math.Min(srcH - 1, (int)Math.Round(cropPx.Y)));
            int w = Math.Max(1, Math.Min(srcW - x, (int)Math.Round(cropPx.Width)));
            int h = Math.Max(1, Math.Min(srcH - y, (int)Math.Round(cropPx.Height)));

            float[] dst = ColorMath.UnpackFp16PremulRegionToLinearStraight(fullFp16Bytes, srcW, srcH, x, y, w, h);

            return BuildSubRegionDocumentAndTranslate(
                dst,
                x, y, w, h,
                optionalFullOriginalSdrBase: null,
                srcW, srcH,
                isPureSdrRegion,
                device,
                out outStrokes,
                out outZOrders,
                out outAnnotations,
                createGpuBitmap,
                normalizationPlan);
        }

        private LoadedImageDocument BuildSubRegionDocumentAndTranslate(
            float[] dst,
            int x,
            int y,
            int w,
            int h,
            float[] optionalFullOriginalSdrBase,
            int srcW,
            int srcH,
            bool isPureSdrRegion,
            CanvasDevice device,
            out List<InkStroke> outStrokes,
            out List<long> outZOrders,
            out List<VectorAnnotation> outAnnotations,
            bool createGpuBitmap,
            CrossScreenNormalizationPlan normalizationPlan)
        {
            int rowFloats = w * 4;

            if (!isPureSdrRegion && normalizationPlan != null && normalizationPlan.IsApplied)
            {
                ApplyCrossScreenNormalization(dst, x, y, w, h, normalizationPlan);
            }

            ImageFileFormat outFormat = isPureSdrRegion ? ImageFileFormat.Png : ImageFileFormat.Jxr;
            ImageColorInfo outColorInfo;
            if (isPureSdrRegion)
            {
                outColorInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.Srgb,
                    LuminanceReference = LuminanceReference.SdrRelative,
                    IsHdr = false
                };
            }
            else
            {
                outColorInfo = new ImageColorInfo
                {
                    Kind = ColorEncodingKind.ScRgbLinear,
                    LuminanceReference = LuminanceReference.HdrAbsolute80Nits,
                    IsHdr = true
                };
            }

            var subDoc = new LoadedImageDocument(
                outFormat,
                w,
                h,
                dst,
                outColorInfo,
                createGpuBitmap ? device : null,
                calculateLuminanceStats: createGpuBitmap);

            if (!isPureSdrRegion && normalizationPlan != null && normalizationPlan.IsApplied && normalizationPlan.UseStandard203SdrLayerReference)
            {
                subDoc.SdrLayerSettings.ReferenceWhiteMode = SdrReferenceWhiteMode.Standard203Nits;
            }

            // 若源全图带有原 SDR 层（少见，主要用于自测或编辑回传），同步裁切
            if (optionalFullOriginalSdrBase != null && optionalFullOriginalSdrBase.Length == srcW * srcH * 4)
            {
                float[] sdrDst = new float[w * h * 4];
                for (int row = 0; row < h; row++)
                {
                    int srcOff = ((y + row) * srcW + x) * 4;
                    int dstOff = row * rowFloats;
                    Buffer.BlockCopy(optionalFullOriginalSdrBase, srcOff * sizeof(float), sdrDst, dstOff * sizeof(float), rowFloats * sizeof(float));
                }
                subDoc.SetOriginalSdrBase(sdrDst);
            }

            // 平移所有笔迹（保留原始 ZOrder）
            var srcStrokes = DryStrokeContainer.GetStrokes();
            SyncDryStrokeZOrdersLength();
            outStrokes = new List<InkStroke>(srcStrokes.Count);
            outZOrders = new List<long>(srcStrokes.Count);
            var translation = Matrix3x2.CreateTranslation(-x, -y);
            var cropBounds = new Rect(0, 0, w, h);

            for (int i = 0; i < srcStrokes.Count; i++)
            {
                var clone = srcStrokes[i].Clone();
                clone.PointTransform = Matrix3x2.Multiply(clone.PointTransform, translation);
                Rect br = clone.BoundingRect;
                double pad = Math.Max(clone.DrawingAttributes.Size.Width, clone.DrawingAttributes.Size.Height) + 2.0;
                Rect expanded = new Rect(br.X - pad, br.Y - pad, br.Width + pad * 2.0, br.Height + pad * 2.0);
                if (RectsIntersect(expanded, cropBounds))
                {
                    outStrokes.Add(clone);
                    outZOrders.Add(DryStrokeZOrders[i]);
                }
            }

            // 平移所有矢量标注并过滤完全在选区外的对象
            outAnnotations = new List<VectorAnnotation>(VectorAnnotations.Count);
            for (int i = 0; i < VectorAnnotations.Count; i++)
            {
                var a = VectorAnnotations[i];
                if (a == null) continue;
                var clone = a.Clone(preserveId: true);
                clone.Translate(-x, -y);
                if (clone.IntersectsImageBounds(w, h))
                {
                    outAnnotations.Add(clone);
                }
            }

            return subDoc;
        }

        private static void ApplyCrossScreenNormalization(
            float[] dst,
            int cropX,
            int cropY,
            int cropW,
            int cropH,
            CrossScreenNormalizationPlan plan)
        {
            int cropR = cropX + cropW;
            int cropB = cropY + cropH;

            for (int i = 0; i < plan.Regions.Count; i++)
            {
                var region = plan.Regions[i];
                if (region?.Monitor == null || Math.Abs(region.Scale - 1.0f) <= 1e-4f)
                    continue;

                var mr = region.Monitor.VirtualPixelRect;
                int interL = Math.Max(cropX, (int)Math.Round(mr.Left));
                int interT = Math.Max(cropY, (int)Math.Round(mr.Top));
                int interR = Math.Min(cropR, (int)Math.Round(mr.Right));
                int interB = Math.Min(cropB, (int)Math.Round(mr.Bottom));
                if (interR <= interL || interB <= interT)
                    continue;

                int localL = interL - cropX;
                int localT = interT - cropY;
                int localR = interR - cropX;
                int localB = interB - cropY;
                int regionPixels = (localR - localL) * (localB - localT);
                float scale = region.Scale;

                void ScaleRow(int row)
                {
                    int rowBase = row * cropW * 4;
                    for (int col = localL; col < localR; col++)
                    {
                        int idx = rowBase + col * 4;
                        dst[idx] *= scale;
                        dst[idx + 1] *= scale;
                        dst[idx + 2] *= scale;
                    }
                }

                if (regionPixels >= 65536)
                {
                    Parallel.For(localT, localB, ScaleRow);
                }
                else
                {
                    for (int row = localT; row < localB; row++)
                    {
                        ScaleRow(row);
                    }
                }
            }
        }

        private static bool RectsIntersect(Rect a, Rect b)
        {
            return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
        }
    }
}

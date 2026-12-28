using MicroWinUI.Imaging;
using System;
using System.Collections.Generic;
using Windows.UI.Input.Inking;

namespace MicroWinUI.Rendering
{
    /// <summary>
    /// 图像工作空间像素快照（非裁剪操作间结构共享同一引用，零像素内存拷贝）
    /// </summary>
    public sealed class ImagePixelSnapshot
    {
        public int PixelWidth { get; }
        public int PixelHeight { get; }
        public float[] WorkingLinearRgba { get; }
        public float[] OriginalSdrBaseLinearRgba { get; }

        public ImagePixelSnapshot(
            int pixelWidth,
            int pixelHeight,
            float[] workingLinearRgba,
            float[] originalSdrBaseLinearRgba)
        {
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
            WorkingLinearRgba = workingLinearRgba;
            OriginalSdrBaseLinearRgba = originalSdrBaseLinearRgba;
        }
    }

    /// <summary>
    /// 编辑器单步完整状态快照（像素引用结构共享，笔迹/矢量/SDR 参数深拷贝隔离）
    /// </summary>
    public sealed class EditorStateSnapshot
    {
        public ImagePixelSnapshot Pixels { get; }
        public double InkLogicalWidth { get; }
        public double InkLogicalHeight { get; }
        public IReadOnlyList<InkStroke> Strokes { get; }
        public IReadOnlyList<long> StrokeZOrders { get; }
        public IReadOnlyList<VectorAnnotation> Annotations { get; }
        public UltraHdrSdrLayerSettings SdrLayerSettings { get; }
        public string ActionName { get; }

        public EditorStateSnapshot(
            ImagePixelSnapshot pixels,
            double inkLogicalWidth,
            double inkLogicalHeight,
            IReadOnlyList<InkStroke> strokes,
            IReadOnlyList<VectorAnnotation> annotations,
            UltraHdrSdrLayerSettings sdrLayerSettings,
            string actionName = null,
            IReadOnlyList<long> strokeZOrders = null)
        {
            Pixels = pixels;
            InkLogicalWidth = inkLogicalWidth;
            InkLogicalHeight = inkLogicalHeight;
            CloneStrokesWithZOrders(strokes, strokeZOrders, out var clonedStrokes, out var clonedZOrders);
            Strokes = clonedStrokes;
            StrokeZOrders = clonedZOrders;
            Annotations = CloneAnnotations(annotations);
            SdrLayerSettings = CloneSdrLayerSettings(sdrLayerSettings);
            ActionName = actionName ?? string.Empty;
        }

        private static void CloneStrokesWithZOrders(
            IReadOnlyList<InkStroke> source,
            IReadOnlyList<long> sourceZOrders,
            out List<InkStroke> clonedStrokes,
            out List<long> clonedZOrders)
        {
            clonedStrokes = new List<InkStroke>();
            clonedZOrders = new List<long>();
            if (source == null || source.Count == 0)
                return;

            bool hasMatchingZ = sourceZOrders != null && sourceZOrders.Count == source.Count;
            for (int i = 0; i < source.Count; i++)
            {
                var s = source[i];
                if (s != null)
                {
                    clonedStrokes.Add(s.Clone());
                    if (hasMatchingZ)
                    {
                        clonedZOrders.Add(sourceZOrders[i]);
                    }
                }
            }
        }

        public static List<InkStroke> CloneStrokes(IReadOnlyList<InkStroke> source)
        {
            var result = new List<InkStroke>();
            if (source == null || source.Count == 0)
                return result;

            for (int i = 0; i < source.Count; i++)
            {
                var s = source[i];
                if (s != null)
                {
                    result.Add(s.Clone());
                }
            }
            return result;
        }

        public static List<VectorAnnotation> CloneAnnotations(IReadOnlyList<VectorAnnotation> source)
        {
            var result = new List<VectorAnnotation>();
            if (source == null || source.Count == 0)
                return result;

            for (int i = 0; i < source.Count; i++)
            {
                var a = source[i];
                if (a != null)
                {
                    result.Add(a.Clone(preserveId: true));
                }
            }
            return result;
        }

        public static UltraHdrSdrLayerSettings CloneSdrLayerSettings(UltraHdrSdrLayerSettings source)
        {
            if (source == null)
                return new UltraHdrSdrLayerSettings();

            return new UltraHdrSdrLayerSettings
            {
                UseOriginalSdrBase = source.UseOriginalSdrBase,
                ReferenceWhiteMode = source.ReferenceWhiteMode,
                PreserveSdrUnchanged = source.PreserveSdrUnchanged,
                ExposureEv = source.ExposureEv,
                Contrast = source.Contrast,
                Saturation = source.Saturation,
                HighlightRollOffKnee = source.HighlightRollOffKnee
            };
        }

        public static bool AreSdrLayerSettingsEqual(UltraHdrSdrLayerSettings a, UltraHdrSdrLayerSettings b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.UseOriginalSdrBase == b.UseOriginalSdrBase &&
                   a.ReferenceWhiteMode == b.ReferenceWhiteMode &&
                   a.PreserveSdrUnchanged == b.PreserveSdrUnchanged &&
                   Math.Abs(a.ExposureEv - b.ExposureEv) < 1e-4f &&
                   Math.Abs(a.Contrast - b.Contrast) < 1e-4f &&
                   Math.Abs(a.Saturation - b.Saturation) < 1e-4f &&
                   Math.Abs(a.HighlightRollOffKnee - b.HighlightRollOffKnee) < 1e-4f;
        }
    }

    /// <summary>
    /// 通用撤销/还原历史栈管理器（支持容量上限淘汰最旧快照与状态变更通知）
    /// </summary>
    public sealed class UndoHistoryManager<TSnapshot> where TSnapshot : class
    {
        public event EventHandler HistoryChanged;

        private readonly List<TSnapshot> _undoList = new List<TSnapshot>();
        private readonly Stack<TSnapshot> _redoStack = new Stack<TSnapshot>();
        private TSnapshot _current;

        public int MaxCapacity { get; }
        public TSnapshot Current => _current;
        public int UndoCount => _undoList.Count;
        public int RedoCount => _redoStack.Count;
        public bool CanUndo => _undoList.Count > 0;
        public bool CanRedo => _redoStack.Count > 0;

        public UndoHistoryManager(int maxCapacity = 50)
        {
            MaxCapacity = Math.Max(1, maxCapacity);
        }

        public void Reset(TSnapshot initialState)
        {
            _undoList.Clear();
            _redoStack.Clear();
            _current = initialState;
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Clear()
        {
            _undoList.Clear();
            _redoStack.Clear();
            _current = null;
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Push(TSnapshot newState)
        {
            if (newState == null) return;

            if (_current != null)
            {
                _undoList.Add(_current);
                while (_undoList.Count > MaxCapacity)
                {
                    _undoList.RemoveAt(0);
                }
            }

            _current = newState;
            _redoStack.Clear();
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool TryUndo(out TSnapshot restored)
        {
            if (_undoList.Count == 0)
            {
                restored = null;
                return false;
            }

            int lastIdx = _undoList.Count - 1;
            TSnapshot prev = _undoList[lastIdx];
            _undoList.RemoveAt(lastIdx);

            if (_current != null)
            {
                _redoStack.Push(_current);
            }

            _current = prev;
            restored = prev;
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public bool TryRedo(out TSnapshot restored)
        {
            if (_redoStack.Count == 0)
            {
                restored = null;
                return false;
            }

            TSnapshot next = _redoStack.Pop();
            if (_current != null)
            {
                _undoList.Add(_current);
                while (_undoList.Count > MaxCapacity)
                {
                    _undoList.RemoveAt(0);
                }
            }

            _current = next;
            restored = next;
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public void ReplaceCurrent(TSnapshot updated)
        {
            _current = updated;
        }
    }
}

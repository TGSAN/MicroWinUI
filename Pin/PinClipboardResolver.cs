using Microsoft.Graphics.Canvas;
using MicroWinUI.Imaging;
using System;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MicroWinUI.Pin
{
    /// <summary>
    /// 从系统剪贴板解析贴图内容（优先级：Ultra HDR PNG -> Ultra HDR JPEG -> 单张图像文件 -> CF_DIB 位图 -> 色号 -> 普通文本）
    /// </summary>
    public static class PinClipboardResolver
    {
        private static readonly string[] NativeCodecExtensions = { ".jxr", ".png", ".jpg", ".jpeg", ".jxl" };
        private static readonly string[] FallbackBitmapExtensions = { ".bmp", ".gif", ".tif", ".tiff" };

        private sealed class ClipboardSnapshot
        {
            public byte[] PngBytes;
            public byte[] JpegBytes;
            public string FilePath;
            public byte[] BitmapBgra;
            public int BitmapWidth;
            public int BitmapHeight;
            public string Text;
        }

        public static async Task<PinPayload> TryResolveFromClipboardAsync(CanvasDevice device)
        {
            var snap = CaptureClipboardSnapshotOnSta();
            if (snap == null) return null;

            string associatedText = PinPayload.NormalizeAssociatedText(snap.Text);

            // 1. 纯内存 "PNG"（支持 Ultra HDR PNG / 16-bit HDR PNG / 带 Alpha SDR PNG）
            if (snap.PngBytes != null && snap.PngBytes.Length > 8)
            {
                try
                {
                    var doc = await ImageCodecService.LoadFromBytesAsync(snap.PngBytes, device, "clipboard.png");
                    if (doc != null) return PinPayload.FromImage(doc, associatedText);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"从剪贴板 PNG 解析贴图失败: {ex.Message}");
                }
            }

            // 2. 纯内存 "JFIF" / "image/jpeg"（支持 Ultra HDR JPEG）
            if (snap.JpegBytes != null && snap.JpegBytes.Length > 8)
            {
                try
                {
                    var doc = await ImageCodecService.LoadFromBytesAsync(snap.JpegBytes, device, "clipboard.jpg");
                    if (doc != null) return PinPayload.FromImage(doc, associatedText);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"从剪贴板 JPEG 解析贴图失败: {ex.Message}");
                }
            }

            // 3. 单张受支持图像文件
            if (!string.IsNullOrEmpty(snap.FilePath) && File.Exists(snap.FilePath))
            {
                string ext = Path.GetExtension(snap.FilePath)?.ToLowerInvariant() ?? string.Empty;
                if (Array.IndexOf(NativeCodecExtensions, ext) >= 0)
                {
                    try
                    {
                        var doc = await ImageCodecService.LoadFromPathAsync(snap.FilePath, device);
                        if (doc != null) return PinPayload.FromImage(doc, associatedText);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"从剪贴板文件加载贴图失败: {ex.Message}");
                    }
                }
                else if (Array.IndexOf(FallbackBitmapExtensions, ext) >= 0)
                {
                    try
                    {
                        using (var bmp = new Bitmap(snap.FilePath))
                        {
                            var doc = CreateDocumentFromBitmap(bmp, device);
                            if (doc != null) return PinPayload.FromImage(doc, associatedText);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"从剪贴板位图文件加载贴图失败: {ex.Message}");
                    }
                }
            }

            // 4. 标准 CF_DIB / Bitmap 兜底
            if (snap.BitmapBgra != null && snap.BitmapWidth > 0 && snap.BitmapHeight > 0)
            {
                try
                {
                    var doc = CreateDocumentFromBgra(snap.BitmapBgra, snap.BitmapWidth, snap.BitmapHeight, device);
                    if (doc != null) return PinPayload.FromImage(doc, associatedText);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"从剪贴板 Bitmap 加载贴图失败: {ex.Message}");
                }
            }

            // 5. 色号识别 / 普通文本
            if (!string.IsNullOrEmpty(snap.Text))
            {
                if (ColorCodeParser.TryParse(snap.Text, out var parsedColor))
                {
                    return PinPayload.FromColor(parsedColor);
                }
                if (!string.IsNullOrWhiteSpace(snap.Text))
                {
                    return PinPayload.FromText(snap.Text);
                }
            }

            return null;
        }

        private static ClipboardSnapshot CaptureClipboardSnapshotOnSta()
        {
            var snap = new ClipboardSnapshot();
            IDataObject dataObj = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    dataObj = Clipboard.GetDataObject();
                    break;
                }
                catch
                {
                    System.Threading.Thread.Sleep(15);
                }
            }
            if (dataObj == null) return null;

            snap.PngBytes = TryReadBytes(dataObj, "PNG");
            snap.JpegBytes = TryReadBytes(dataObj, "JFIF") ?? TryReadBytes(dataObj, "image/jpeg");

            try
            {
                if (dataObj.GetDataPresent(DataFormats.FileDrop) &&
                    dataObj.GetData(DataFormats.FileDrop) is string[] files &&
                    files.Length == 1)
                {
                    snap.FilePath = files[0];
                }
            }
            catch { }

            // 仅在无 PNG/JPEG 内存流时才锁定位图做回退拷贝，避免多余开销
            if (snap.PngBytes == null && snap.JpegBytes == null && string.IsNullOrEmpty(snap.FilePath))
            {
                try
                {
                    if (Clipboard.ContainsImage())
                    {
                        using (var img = Clipboard.GetImage())
                        {
                            if (img is Bitmap bmp)
                            {
                                snap.BitmapBgra = ExtractBgraFromBitmap(bmp, out int w, out int h);
                                snap.BitmapWidth = w;
                                snap.BitmapHeight = h;
                            }
                            else if (img != null)
                            {
                                using (var conv = new Bitmap(img))
                                {
                                    snap.BitmapBgra = ExtractBgraFromBitmap(conv, out int w, out int h);
                                    snap.BitmapWidth = w;
                                    snap.BitmapHeight = h;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            // 始终尝试读取伴随文本，以支持复合剪贴板内容（图片 + 文本）在右键菜单中额外复制文本
            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                {
                    snap.Text = Clipboard.GetText(TextDataFormat.UnicodeText);
                }
                else if (Clipboard.ContainsText())
                {
                    snap.Text = Clipboard.GetText();
                }
            }
            catch { }

            return snap;
        }

        private static byte[] TryReadBytes(IDataObject dataObj, string format)
        {
            try
            {
                if (!dataObj.GetDataPresent(format))
                    return null;

                object raw = dataObj.GetData(format);
                if (raw is MemoryStream ms)
                {
                    return ms.ToArray();
                }
                if (raw is Stream stream)
                {
                    if (stream.CanSeek) stream.Position = 0;
                    using (var copy = new MemoryStream())
                    {
                        stream.CopyTo(copy);
                        return copy.ToArray();
                    }
                }
                if (raw is byte[] arr && arr.Length > 0)
                {
                    return arr;
                }
            }
            catch { }
            return null;
        }

        private static byte[] ExtractBgraFromBitmap(Bitmap src, out int width, out int height)
        {
            width = src.Width;
            height = src.Height;
            if (width <= 0 || height <= 0) return null;

            using (var argb = src.PixelFormat == PixelFormat.Format32bppArgb
                ? null
                : new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                Bitmap target = src;
                if (argb != null)
                {
                    using (var g = Graphics.FromImage(argb))
                    {
                        g.DrawImage(src, 0, 0, width, height);
                    }
                    target = argb;
                }

                var rect = new Rectangle(0, 0, width, height);
                var data = target.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    byte[] bgra = new byte[width * height * 4];
                    if (data.Stride == width * 4)
                    {
                        Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
                    }
                    else
                    {
                        for (int y = 0; y < height; y++)
                        {
                            Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bgra, y * width * 4, width * 4);
                        }
                    }
                    return bgra;
                }
                finally
                {
                    target.UnlockBits(data);
                }
            }
        }

        private static LoadedImageDocument CreateDocumentFromBitmap(Bitmap bmp, CanvasDevice device)
        {
            byte[] bgra = ExtractBgraFromBitmap(bmp, out int w, out int h);
            return CreateDocumentFromBgra(bgra, w, h, device);
        }

        private static LoadedImageDocument CreateDocumentFromBgra(byte[] bgra, int w, int h, CanvasDevice device)
        {
            if (bgra == null || w <= 0 || h <= 0) return null;
            float[] lin = new float[w * h * 4];
            bool hasAlpha = false;
            for (int i = 0; i < w * h * 4; i += 4)
            {
                float b = (float)ColorMath.SrgbToLinear(bgra[i] / 255.0);
                float g = (float)ColorMath.SrgbToLinear(bgra[i + 1] / 255.0);
                float r = (float)ColorMath.SrgbToLinear(bgra[i + 2] / 255.0);
                float a = bgra[i + 3] / 255.0f;
                if (bgra[i + 3] < 255) hasAlpha = true;
                lin[i] = r;
                lin[i + 1] = g;
                lin[i + 2] = b;
                lin[i + 3] = a;
            }

            var info = new ImageColorInfo
            {
                Kind = ColorEncodingKind.Srgb,
                LuminanceReference = LuminanceReference.SdrRelative,
                IsHdr = false
            };

            return new LoadedImageDocument(ImageFileFormat.Png, w, h, lin, info, device)
            {
                HasAlpha = hasAlpha
            };
        }
    }
}

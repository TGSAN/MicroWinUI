using MicroWinUI.Imaging;
using System;

namespace MicroWinUI.Pin
{
    public enum PinContentKind
    {
        Image,
        Text,
        ColorSwatch
    }

    /// <summary>
    /// 贴图窗口内容载荷（支持真 HDR/SDR 图像、文本卡片与色号卡片）
    /// </summary>
    public sealed class PinPayload : IDisposable
    {
        public PinContentKind Kind { get; set; }
        public LoadedImageDocument ImageDocument { get; set; }
        public string TextContent { get; set; }
        public ParsedColorCode ColorInfo { get; set; }

        public bool HasTextContent => !string.IsNullOrEmpty(TextContent);

        public static string NormalizeAssociatedText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            string cleaned = text.Replace("\uFFFC", string.Empty);
            if (string.IsNullOrWhiteSpace(cleaned))
                return null;
            return text;
        }

        public static PinPayload FromImage(LoadedImageDocument doc, string associatedText = null) => new PinPayload
        {
            Kind = PinContentKind.Image,
            ImageDocument = doc,
            TextContent = NormalizeAssociatedText(associatedText)
        };

        public static PinPayload FromText(string text) => new PinPayload
        {
            Kind = PinContentKind.Text,
            TextContent = text ?? string.Empty
        };

        public static PinPayload FromColor(ParsedColorCode color) => new PinPayload
        {
            Kind = PinContentKind.ColorSwatch,
            ColorInfo = color,
            TextContent = color?.OriginalText ?? string.Empty
        };

        public void Dispose()
        {
            ImageDocument?.Dispose();
            ImageDocument = null;
        }
    }
}

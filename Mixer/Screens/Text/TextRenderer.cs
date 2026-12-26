using System.Globalization;
using System.Text;
using SkiaSharp;

namespace HaishinKit.Mixer.Screens;

/// <summary>Transparent, bold text rendering supplied by the optional HaishinKit.ScreenObjects.All assembly.</summary>
public static class TextScreenObjectExtensions
{
    extension(TextScreenObject)
    {
        /// <summary>Draws plain text within the requested bounds. Lines wrap and clip at the bottom.</summary>
        public static TextScreenObject Render(string value, int width, int height, double fontSize = 32,
            uint color = 0xFFFFFFFF, string? fontFamily = null) =>
            new(new ScreenText(value, fontSize, color), text => Rasterize(text, width, height, fontFamily));
    }

    static ScreenFrame Rasterize(ScreenText text, int width, int height, string? fontFamily)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 8_388_608)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid text raster dimensions.");
        if (text.FontSize is < 1 or > 1024 || text.Value.Length > 65536)
            throw new ArgumentOutOfRangeException(nameof(text));

        using var face = SKTypeface.FromFamilyName(fontFamily, SKFontStyle.Bold);
        using var font = new SKFont(face, (float)text.FontSize);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(text.Color) };
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        DrawLines(canvas, text.Value, width, height, font, paint);
        // The mixer expects straight alpha, including the antialiased edges of glyphs.
        using var image = SKImage.FromBitmap(bitmap);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var straight = new SKBitmap(info);
        if (!image.ReadPixels(info, straight.GetPixels(), straight.RowBytes, 0, 0))
            throw new InvalidOperationException("Cannot read text pixels.");
        return ScreenFrame.FromBgra32(straight.GetPixelSpan(), width, height, straight.RowBytes);
    }

    static void DrawLines(SKCanvas canvas, string value, int width, int height, SKFont primary, SKPaint paint)
    {
        var fallbacks = new List<SKFont>();
        var metrics = primary.Metrics;
        float lineHeight = Math.Max(1, metrics.Descent - metrics.Ascent + metrics.Leading);
        float top = 0;
        try
        {
            foreach (var paragraph in value.AsSpan().EnumerateLines())
            {
                if (top >= height) return;
                int start = 0, end = 0;
                float x = 0, runWidth = 0;
                var run = primary;
                while (end < paragraph.Length)
                {
                    var rest = paragraph[end..];
                    int length = StringInfo.GetNextTextElementLength(rest);
                    Rune.DecodeFromUtf16(rest, out var rune, out _);
                    var font = SelectFont(rune.Value);
                    float advance = font.MeasureText(rest[..length], paint);
                    bool wrap = x + runWidth > 0 && x + runWidth + advance > width;
                    if (wrap || font != run)
                    {
                        if (end > start)
                            canvas.DrawText(paragraph[start..end].ToString(), x, top - metrics.Ascent, SKTextAlign.Left, run, paint);
                        if (wrap && (top += lineHeight) >= height) return;
                        x = wrap ? 0 : x + runWidth;
                        start = end;
                        runWidth = 0;
                        run = font;
                    }
                    runWidth += advance;
                    end += length;
                }
                if (end > start)
                    canvas.DrawText(paragraph[start..end].ToString(), x, top - metrics.Ascent, SKTextAlign.Left, run, paint);
                top += lineHeight;
            }
        }
        finally
        {
            foreach (var font in fallbacks) font.Dispose();
        }

        SKFont SelectFont(int character)
        {
            if (primary.ContainsGlyph(character)) return primary;
            foreach (var font in fallbacks)
                if (font.ContainsGlyph(character)) return font;
            using var face = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Bold,
                [CultureInfo.CurrentUICulture.Name], character);
            if (face == null) return primary;
            var fallback = new SKFont(face, primary.Size);
            fallbacks.Add(fallback);
            return fallback;
        }
    }
}

using SkiaSharp;

namespace HaishinKit.Mixer.Screens;

/// <summary>Bounded image decoding supplied by the optional HaishinKit.ScreenObjects.All assembly.</summary>
public static class ImageScreenObjectExtensions
{
    const int MaximumBytes = 32 * 1024 * 1024;

    extension(ImageScreenObject)
    {
        /// <summary>Decodes a local still image once. No file handle survives this call.</summary>
        public static ImageScreenObject Load(string path)
        {
            using var input = File.OpenRead(path);
            return DecodeImage(input);
        }

        public static ImageScreenObject Decode(byte[] encoded)
        {
            using var input = new MemoryStream(encoded, writable: false);
            return DecodeImage(input);
        }

        /// <summary>Returns a portable PNG for scene caches, bounded to 3840x2160 or 2160x3840.</summary>
        public static byte[] NormalizePng(byte[] encoded)
        {
            using var input = new MemoryStream(encoded, writable: false);
            return Normalize(input);
        }

        public static byte[] NormalizePng(string path)
        {
            using var input = File.OpenRead(path);
            return Normalize(input);
        }
    }

    static SKCodec Open(Stream input)
    {
        if (input.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("Invalid image file size.");
        var codec = SKCodec.Create(input) ?? throw new InvalidDataException("Unsupported image.");
        var info = codec.Info;
        if (info.Width > 0 && info.Height > 0 && (long)info.Width * info.Height <= 32_000_000) return codec;
        codec.Dispose();
        throw new InvalidDataException("Invalid image dimensions.");
    }

    static ImageScreenObject DecodeImage(Stream input)
    {
        using var codec = Open(input);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var pixels = new byte[info.BytesSize];
        if (codec.GetPixels(info, pixels) != SKCodecResult.Success) throw new InvalidDataException("Invalid image.");
        return ImageScreenObject.FromBgra32(pixels, info.Width, info.Height, info.RowBytes);
    }

    static byte[] Normalize(Stream input)
    {
        using var codec = Open(input);
        using var image = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Invalid image.");
        int w = image.Width, h = image.Height;
        double scale = Math.Min(1, Math.Min((w >= h ? 3840d : 2160d) / w, (h > w ? 3840d : 2160d) / h));
        var size = new SKImageInfo(Math.Max(2, (int)(w * scale) & ~1), Math.Max(2, (int)(h * scale) & ~1));
        using var resized = image.Resize(size, SKSamplingOptions.Default) ?? throw new InvalidDataException("Cannot resize image.");
        using var png = resized.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Cannot encode image.");
        if (png.Size > MaximumBytes) throw new InvalidDataException("Normalized image exceeds the image size limit.");
        return png.ToArray();
    }
}

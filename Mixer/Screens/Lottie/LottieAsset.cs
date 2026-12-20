using System.IO;
using System.Text;
using System.Text.Json;

namespace HaishinKit.Mixer.Screens.Lottie;

public sealed class LottieAsset
{
    private const int MaxBytes = 4 * 1024 * 1024;

    private LottieAsset(string json, double width, double height)
    {
        Json = json;
        compositionWidth = width;
        compositionHeight = height;
        width = Math.Ceiling(width);
        height = Math.Ceiling(height);
        double scale = Math.Min(1, Math.Min(1280d / width, 720d / height));
        Width = Math.Max(2, 2 * (int)Math.Round(width * scale / 2));
        Height = Math.Max(2, 2 * (int)Math.Round(height * scale / 2));
    }

    private readonly double compositionWidth;
    private readonly double compositionHeight;

    public string Json { get; }
    public int Width { get; }
    public int Height { get; }

    internal ScreenPlacement ResolvePlacement(ScreenPlacement bounds)
    {
        if (!bounds.Cover) return bounds.Fit ? Fit(bounds, center: true) : bounds;

        // Aspect fill rounds the overflowing axis outwards to cover the entire canvas.
        static int EvenCeiling(double value) => checked((int)Math.Ceiling(value / 2) * 2);
        int width = bounds.Width, height = bounds.Height;
        if (width * compositionHeight > height * compositionWidth)
            height = EvenCeiling(width * compositionHeight / compositionWidth);
        else if (width * compositionHeight < height * compositionWidth)
            width = EvenCeiling(height * compositionWidth / compositionHeight);
        return new(checked(bounds.X + ((bounds.Width - width) / 2 & ~1)),
            checked(bounds.Y + ((bounds.Height - height) / 2 & ~1)), width, height)
            { ClipSize = (bounds.Width, bounds.Height) };
    }

    public ScreenPlacement Fit(ScreenPlacement bounds, bool center)
    {
        // The renderer fills its viewport, which may have a rounded aspect ratio.
        // Use the original composition dimensions to fit once at the destination.
        double aspect = compositionWidth / compositionHeight;
        bool widthLimitsFit = (double)bounds.Width / bounds.Height <= aspect;
        int fittedWidth = widthLimitsFit ? bounds.Width : Math.Max(2, (int)Math.Floor(bounds.Height * aspect) & ~1);
        int fittedHeight = widthLimitsFit ? Math.Max(2, (int)Math.Floor(bounds.Width / aspect) & ~1) : bounds.Height;
        return new(bounds.X + (center ? ((bounds.Width - fittedWidth) / 2 & ~1) : 0),
            bounds.Y + (center ? ((bounds.Height - fittedHeight) / 2 & ~1) : 0), fittedWidth, fittedHeight);
    }

    public static LottieAsset Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Load(stream);
    }

    public static LottieAsset Load(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        return Load(stream);
    }

    private static LottieAsset Load(Stream stream)
    {
        CheckSize(stream.Length);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return Parse(reader.ReadToEnd());
    }

    public static LottieAsset Parse(string json)
    {
        CheckSize(Encoding.UTF8.GetByteCount(json));
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Select a valid Lottie JSON file.");

        double width = ReadNumber(root, "w");
        double height = ReadNumber(root, "h");
        double frameRate = ReadNumber(root, "fr");
        double frameCount = ReadNumber(root, "op") - ReadNumber(root, "ip");
        if (width is not (> 0 and <= int.MaxValue) || height is not (> 0 and <= int.MaxValue) ||
            frameRate is not (> 0 and < double.PositiveInfinity) ||
            frameCount is not (>= 1 and < double.PositiveInfinity) ||
            !root.TryGetProperty("layers", out JsonElement layers) || layers.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Select a valid Lottie JSON file.");

        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                if (asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("p", out JsonElement path) &&
                    (path.ValueKind != JsonValueKind.String ||
                     !path.GetString()!.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ||
                     ReadNumber(asset, "e") != 1))
                    throw new InvalidDataException("Embed images in the Lottie JSON.");
            }
        }

        return new LottieAsset(json, width, height);
    }

    private static double ReadNumber(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double number) ? number : double.NaN;

    private static void CheckSize(long size)
    {
        if (size > MaxBytes)
            throw new InvalidDataException("Lottie JSON files can be up to 4 MiB.");
    }
}

using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Screens.Scene;

namespace RtmpMonitor;

// Snapshots travel between the editor and the render thread. Only the editor creates Avalonia objects.
internal sealed record SceneLayout(ScreenObjectSnapshot Root, SceneLayer[] Layers)
{
    internal static SceneLayout New(string name)
    {
        var root = new ScreenObjectSnapshot("container", Guid.NewGuid().ToString(), new(1280, 720), true,
            default, 0, 0, new Dictionary<string, string> { ["name"] = name }, []);
        return new(root, [SceneLayer.Create(TestSignalScreenObject.TypeIdentifier, root.Size)]);
    }

    public override string ToString() => Root.Elements.GetValueOrDefault("name", "シーン");

    internal VideoLayer[] Render(ScreenFrame test, ScreenFrame? camera, int width, int height)
    {
        var output = new List<VideoLayer>(Layers.Length);
        foreach (var (node, raster, _) in Layers)
        {
            if (!node.IsVisible) continue;
            var source = node.Type switch { "video" => camera, TestSignalScreenObject.TypeIdentifier => test, _ => raster };
            if (source == null) continue;
            int Scale(int value, int target, int origin) => (int)((long)value * target / origin) & ~1;
            int x = Scale(node.LayoutMargin.Left, width, Root.Size.Width);
            int y = Scale(node.LayoutMargin.Top, height, Root.Size.Height);
            int w = Math.Max(2, Scale(node.Size.Width, width, Root.Size.Width));
            int h = Math.Max(2, Scale(node.Size.Height, height, Root.Size.Height));
            if (node.Type is "video" or "text" || (node.Type == "image" && node.Elements.GetValueOrDefault("preservesAspectRatio") != "false"))
            {
                double scale = Math.Min((double)w / source.Width, (double)h / source.Height);
                int fitWidth = Math.Max(2, (int)(source.Width * scale) & ~1);
                int fitHeight = Math.Max(2, (int)(source.Height * scale) & ~1);
                x += (w - fitWidth) / 2 & ~1;
                y += (h - fitHeight) / 2 & ~1;
                (w, h) = (fitWidth, fitHeight);
            }
            output.Add(new(source.Pixels, source.Width, source.Height, x, y, w, h, Alpha: source.Alpha)
                {
                    Format = source.Format,
                    Opacity = byte.TryParse(node.Elements.GetValueOrDefault("haishinstudio.desktop.opacity",
                        node.Elements.GetValueOrDefault("opacity", "255")), out var opacity) ? opacity : (byte)255,
                    CornerRadius = node.CornerRadius * Math.Min((double)width / Root.Size.Width, (double)height / Root.Size.Height)
                });
        }
        return output.ToArray();
    }

    private static void CountRaster(SceneLayer layer, ref long pixels)
    {
        if (layer.Raster is { } image && (pixels += (long)image.Width * image.Height) > 16_777_216)
            throw new InvalidDataException("Scene raster budget exceeded.");
    }

    internal Dictionary<string, byte[]> CollectResources()
    {
        var resources = new Dictionary<string, byte[]>();
        long pixels = 0, totalBytes = 0;
        foreach (var layer in Layers)
        {
            // Imported images share their decoded raster by resource path. Text is rendered per layer.
            if (layer.ImageBytes is { } bytes)
            {
                if (!resources.TryAdd(layer.Node.Elements["source"]["media/".Length..], bytes)) continue;
                if ((totalBytes += bytes.Length) > SceneFile.MaximumResourceBytes)
                    throw new InvalidDataException("Scene resource budget exceeded.");
            }
            CountRaster(layer, ref pixels);
        }
        return resources;
    }

    internal byte[] Export() =>
        new SceneFile(Root with { Children = Layers.Select(x => x.Node).ToArray() }, CollectResources()).Write();

    internal static SceneLayout Read(string path)
    {
        var file = SceneFile.Read(path);
        var root = file.Snapshot;
        if (file.Rights.Assets.Count != 0 || file.Rights.Scene != null ||
            root.Type is not ("screen" or "container") || !root.IsVisible ||
            root.Size.Width is < 1 or > 8192 || root.Size.Height is < 1 or > 8192 ||
            root.Children.Count > 255)
            throw new NotSupportedException();
        var layers = new List<SceneLayer>();
        var images = new Dictionary<string, ScreenFrame>();
        long pixels = 0;
        foreach (var node in root.Children)
        {
            if (node.Type is not ("video" or TestSignalScreenObject.TypeIdentifier or "text" or "image") ||
                node.Children.Count != 0 || node.HorizontalAlignment != 0 || node.VerticalAlignment != 0 ||
                (node.Type == "video" &&
                    (node.Elements.GetValueOrDefault("track", "0") != "0" ||
                     node.Elements.GetValueOrDefault("preservesAspectRatio", "true") != "true" ||
                     node.Elements.GetValueOrDefault("videoGravity", "resizeAspect") != "resizeAspect")))
                throw new NotSupportedException();
            var m = node.LayoutMargin;
            int w = node.Size.Width == 0 ? checked(root.Size.Width - m.Left - m.Right) : node.Size.Width;
            int h = node.Size.Height == 0 ? checked(root.Size.Height - m.Top - m.Bottom) : node.Size.Height;
            if (!SceneLayer.ValidBounds(m.Left, m.Top, w, h)) throw new InvalidDataException();
            var sized = node with { Size = new(w, h) };
            byte[]? bytes = null;
            if (node.Type == "image")
            {
                if (!node.Elements.TryGetValue("source", out string? src) ||
                    !src.StartsWith("media/", StringComparison.Ordinal) || !file.Resources.TryGetValue(src[6..], out bytes))
                    throw new NotSupportedException();
                if (images.TryGetValue(src, out var raster))
                {
                    layers.Add(new(sized, raster, bytes));
                    continue;
                }
            }
            var layer = SceneLayer.Prepare(sized, bytes);
            CountRaster(layer, ref pixels);
            if (bytes != null) images.Add(node.Elements["source"], layer.Raster!);
            layers.Add(layer);
        }
        return new(root with { Children = [] }, layers.ToArray());
    }
}

internal sealed record SceneLayer(ScreenObjectSnapshot Node, ScreenFrame? Raster, byte[]? ImageBytes)
{
    public override string ToString() =>
        (Node.IsVisible ? "" : "非表示 · ") + Node.Elements.GetValueOrDefault("name", Node.Type);

    internal static bool ValidBounds(int x, int y, int w, int h) =>
        x is >= -8192 and <= 8192 && y is >= -8192 and <= 8192 &&
        w is >= 1 and <= 8192 && h is >= 1 and <= 8192;

    internal static SceneLayer Create(string type, SceneSize size, string? path = null)
    {
        var fields = new Dictionary<string, string>();
        var margin = default(SceneInsets);
        byte[]? bytes = null;
        switch (type)
        {
            case "video":
                fields["name"] = "カメラ";
                fields["track"] = "0";
                fields["videoGravity"] = "resizeAspect";
                break;
            case "text":
                fields["name"] = "テキスト";
                fields["value"] = "HaishinKit";
                fields["fontSize"] = "48";
                fields["color"] = "#FFFFFFFF";
                margin = new(Math.Max(0, size.Height - 112), 32, 0, 0);
                size = new(Math.Min(640, size.Width), 80);
                break;
            case "image":
                if (new FileInfo(path!).Length > SceneFile.MaximumResourceBytes) throw new InvalidDataException();
                bytes = File.ReadAllBytes(path!);
                fields["name"] = Path.GetFileName(path!);
                fields["source"] = $"media/{Guid.NewGuid():N}{Path.GetExtension(path)}";
                fields["preservesAspectRatio"] = "true";
                size = new(Math.Max(1, size.Width / 2), Math.Max(1, size.Height / 2));
                break;
            default:
                fields["name"] = "テスト信号";
                break;
        }
        return Prepare(new(type, Guid.NewGuid().ToString(), size, true, margin, 0, 0, fields, []), bytes);
    }

    internal static SceneLayer Prepare(ScreenObjectSnapshot node, byte[]? bytes)
    {
        if (bytes != null)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException();
            int w = codec.Info.Width, h = codec.Info.Height;
            CheckPixels(w, h);
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var pixels = new byte[info.BytesSize];
            if (codec.GetPixels(info, pixels) != SKCodecResult.Success) throw new InvalidDataException();
            return new(node, ScreenFrame.FromBgra32(pixels, w, h, info.RowBytes), bytes);
        }
        if (node.Type != "text") return new(node, null, null);
        var content = node.Elements.GetValueOrDefault("value", "");
        var (width, height) = node.Size;
        CheckPixels(width, height);
        if (content.Length > 512) throw new InvalidDataException();
        var ink = Color.Parse(node.Elements.GetValueOrDefault("color", "#FFFFFFFF"));
        if (!double.TryParse(node.Elements.GetValueOrDefault("fontSize", "48"), CultureInfo.InvariantCulture, out double font)
            || !(font >= 1 && font <= 1024)) throw new InvalidDataException();
        var text = new FormattedText(content, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default), font, new SolidColorBrush(ink))
            { MaxTextWidth = width, MaxTextHeight = height };
        var size = new PixelSize(width, height);
        using var rendered = new RenderTargetBitmap(size, new Vector(96, 96));
        using (var context = rendered.CreateDrawingContext()) context.DrawText(text, new Point(0, 0));
        using var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        rendered.CopyPixels(buffer);
        var bgra = new byte[height * buffer.RowBytes];
        Marshal.Copy(buffer.Address, bgra, 0, bgra.Length);
        return new(node, ScreenFrame.FromBgra32(bgra, width, height, buffer.RowBytes), null);
    }

    private static void CheckPixels(int width, int height)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 8_388_608)
            throw new InvalidDataException();
    }
}

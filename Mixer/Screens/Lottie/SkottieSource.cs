using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkiaSharp;
using SkiaSharp.Skottie;

namespace HaishinKit.Mixer.Screens.Lottie;

public sealed class SkottieSource : IScreenRenderer
{
    volatile bool closed;
    volatile ScreenFrame? latest;
    volatile string status = "Loading…";
    public ScreenFrame? Latest => latest;
    public string Status => status;

    static readonly SemaphoreSlim workers = new(5);
    public SkottieSource(LottieAsset asset) => Completion = RunAsync(asset);

    async Task RunAsync(LottieAsset asset)
    {
        while (!closed)
        {
            if (!await workers.WaitAsync(100).ConfigureAwait(false)) continue;
            try
            {
                if (!closed) await Task.Factory.StartNew(() => Run(asset), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            }
            finally { workers.Release(); }
            return;
        }
    }

    static string PrepareImages(string json)
    {
        // Skottie requires a base path even for data URIs. Some exporters omit it.
        var root = JsonNode.Parse(json)!;
        if (root["assets"] is not JsonArray assets) return json;
        bool changed = false;
        foreach (var entry in assets)
        {
            if (entry is not JsonObject image || image["p"] == null || image["u"] != null) continue;
            image["u"] = "";
            changed = true;
        }
        return changed ? root.ToJsonString() : json;
    }

    void Run(LottieAsset asset)
    {
        try
        {
            if (closed) return;
            using var data = SKData.CreateCopy(Encoding.UTF8.GetBytes(PrepareImages(asset.Json)));
            // Load embedded images only. Do not fall back to files or network resources.
            using var resources = new SkiaSharp.Resources.DataUriResourceProvider();
            using var builder = Animation.CreateBuilder(AnimationBuilderFlags.None);
            builder.SetResourceProvider(resources);
            using var animation = builder.Build(data) ?? throw new InvalidDataException();
            if (animation.Duration <= TimeSpan.Zero) throw new InvalidDataException();
            int width = asset.Width, height = asset.Height;
            using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(bitmap);
            // Fill the even-sized frame. Scene placement applies the
            // original composition aspect ratio once, independent of viewport rounding.
            var size = animation.Size;
            if (!(size.Width > 0 && size.Height > 0)) throw new InvalidDataException();
            canvas.Scale(width / size.Width, height / size.Height);
            var bounds = new SKRect(0, 0, size.Width, size.Height);
            var clock = Stopwatch.StartNew();
            while (!closed)
            {
                var started = clock.Elapsed;
                canvas.Clear(SKColors.Transparent);
                animation.SeekFrameTime(TimeSpan.FromTicks(started.Ticks % animation.Duration.Ticks), null);
                animation.Render(canvas, bounds);
                canvas.Flush();
                var pixels = bitmap.Bytes;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int a = pixels[i + 3];
                    if (a is 0 or 255) continue;
                    for (int c = 0; c < 3; c++)
                        pixels[i + c] = (byte)Math.Min(255, (pixels[i + c] * 255 + a / 2) / a);
                }
                latest = ScreenFrame.FromBgra32(pixels, width, height, bitmap.RowBytes);
                status = "Playing";
                var wait = TimeSpan.FromMilliseconds(1000d / 30) - (clock.Elapsed - started);
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            latest = null;
            status = "Could not play the Lottie animation. Reload to try again.";
        }
        finally { if (closed) latest = null; }
    }

    public Task Completion { get; }
    public void Dispose() => closed = true;
    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}

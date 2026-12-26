using HaishinKit.Codecs;
using HaishinKit.Codecs.VulkanVideo;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using System.Reflection;
using System.Runtime.CompilerServices;

// Exercise the compiled SDK without loading native libraries or opening a GPU.
internal static class HardwareTimingCheck
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    const long Nominal = 333_333;

    internal static void Run()
    {
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.DecodedFrameDuration", true)!;
        var next = type.GetMethod("Next", Hidden)!.CreateDelegate<Func<TimeSpan, long, long, TimeSpan>>(
            Activator.CreateInstance(type));
        void Picture(long pts, long expected, long sample = 0, long fallback = 0)
        {
            long actual = next(TimeSpan.FromTicks(pts), sample, fallback).Ticks;
            if (actual != expected)
                throw new IOException($"PTS {pts}, sample {sample}, fallback {fallback}: expected {expected}, got {actual}.");
        }

        // A DXGI sample with a duration also establishes the next PTS reference.
        Picture(0, Nominal);
        Picture(666_666, 666_666);
        Picture(1_066_666, 416_667, sample: 416_667);
        Picture(1_233_333, 166_667, sample: -1);
        Picture(1_233_333, 500_000, sample: 500_000);
        Picture(0, Nominal);
        Picture(2_500_000, 2_500_000);
        Picture(5_000_001, Nominal);
        Picture(long.MaxValue, Nominal);
        Picture(long.MinValue, Nominal);
        Picture(long.MinValue + 1, 1);

        // VideoToolbox durations apply only when the PTS delta is unusable.
        Picture(long.MaxValue, 400_000, fallback: 400_000);
        Picture(0, 416_667, fallback: 416_667);
        Picture(166_667, 166_667, fallback: 400_000);
        Picture(166_667, 400_000, fallback: 400_000);
        Picture(2_666_668, Nominal, fallback: -1);
        Console.WriteLine("PASS decoded PTS boundaries and DXGI / VideoToolbox duration precedence.");
        CheckVulkan();
    }

    static void CheckVulkan()
    {
        // Use the actual batch and GPU delivery paths with synthetic pictures.
        var type = typeof(VulkanAv1DecoderFactory).GetNestedType("Decoder", BindingFlags.NonPublic)!;
        var decoder = RuntimeHelpers.GetUninitializedObject(type);
        var frames = new List<(long Pts, long Duration)>();
        VideoDecoderOutput host = (_, pts, duration) => frames.Add((pts.Ticks, duration.Ticks));
        GpuVideoDecoderOutput gpu = (_, pts, duration) => frames.Add((pts.Ticks, duration.Ticks));
        type.GetField("output", Hidden)!.SetValue(decoder, host);
        type.GetField("gpu", Hidden)!.SetValue(decoder, gpu);
        var batch = type.GetMethod("Deliver", Hidden)!.CreateDelegate<Action<IReadOnlyList<VulkanAv1Frame>>>(decoder);
        var deliver = type.GetMethod("DeliverPicture", Hidden)!
            .CreateDelegate<Action<GpuVideoFrame?, ScreenFrame?, TimeSpan>>(decoder);
        var frame = new ScreenFrame(new byte[6], 2, 2);
        using var image = new Image();
        batch([new(TimeSpan.Zero, frame)]);
        batch([]);
        deliver(image, null, TimeSpan.FromTicks(400_000));
        batch([new(TimeSpan.FromTicks(566_667), frame), new(TimeSpan.MaxValue, frame), new(TimeSpan.MinValue, frame)]);
        if (!frames.SequenceEqual([(0L, Nominal), (400_000L, 400_000L), (566_667L, 166_667L),
            (long.MaxValue, Nominal), (long.MinValue, Nominal)]))
            throw new IOException($"Incorrect Vulkan host/GPU frame durations: {string.Join(", ", frames)}.");
        Console.WriteLine("PASS Vulkan host and GPU output share duration history across empty and delayed batches.");
    }

    sealed class Image() : GpuVideoFrame(2, 2, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.VulkanBuffer)
    {
        public override GpuVideoFrame Retain() => throw new IOException("Unexpected retention.");
        public override bool TryCopyTo(Span<byte> destination) => throw new IOException("Unexpected readback.");
        public override void Dispose() { }
    }
}

using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using System.Runtime.CompilerServices;

internal static class SoftwareDrainCheck
{
    public static void Run()
    {
        var registry = new VideoCodecRegistry();
        Check(registry, VideoStreamCodec.Vp8, "libvpx");
        Check(registry, VideoStreamCodec.Vp9, "libvpx");
        Check(registry, VideoStreamCodec.Av1, OperatingSystem.IsWindows() ? "libaom" :
            OperatingSystem.IsMacOS() ? "macos-software" : "linux-software");
        if (OperatingSystem.IsLinux()) Check(registry, VideoStreamCodec.H264AnnexB, "openh264");

        using var output = new HlgVideoOutput(160, 96, VideoStreamCodec.Av1, VideoCompositorMode.Cpu);
        Check(output.Registry, VideoStreamCodec.Av1, "vulkan-av1-hlg-scene", hlg: true);
    }

    private static void Check(VideoCodecRegistry registry, VideoStreamCodec codec, string provider, bool hlg = false)
    {
        // Test the actual provider, including its disposal checks, without the VideoCodec wrapper.
        using var encoder = registry.CreateEncoder(codec, new(160, 96, 30, 400_000), provider);
        var pixels = new byte[160 * 96 * 3 / (hlg ? 1 : 2)];
        const long duration = TimeSpan.TicksPerSecond / 30;
        var header = encoder.ReadSequenceHeader();
        encoder.RequestKeyFrame();
        encoder.SetTargetBitrate(350_000);
        if (encoder.Encode(pixels, 0, duration) is not [{ Timestamp: 0, IsKeyFrame: true }] ||
            encoder.Drain().Count != 0 || encoder.Drain().Count != 0)
            throw new IOException($"Unexpected {provider} {codec} output or repeated drain.");
        if ((codec == VideoStreamCodec.Vp9 || hlg) &&
            (header is not { Length: > 0 } || !header.AsSpan().SequenceEqual(encoder.ReadSequenceHeader())))
            throw new IOException($"Lost {provider} {codec} sequence header after drain.");
        RejectInput<InvalidOperationException>();
        encoder.Dispose();
        RejectInput<ObjectDisposedException>();
        Reject<ObjectDisposedException>(() => encoder.Drain());
        Reject<ObjectDisposedException>(() => encoder.ReadSequenceHeader());
        Console.WriteLine($"PASS {provider} {codec} repeated drain, input and control rejection, disposal.");

        void RejectInput<T>() where T : Exception
        {
            Reject<T>(() => encoder.Encode(pixels, duration, duration));
            Reject<T>(encoder.RequestKeyFrame);
            Reject<T>(() => encoder.SetTargetBitrate(400_000));
        }
    }

    private static void Reject<T>(Action action, [CallerArgumentExpression(nameof(action))] string? operation = null)
        where T : Exception
    {
        try { action(); }
        catch (T error) when (error.GetType() == typeof(T)) { return; }
        throw new IOException($"Expected {typeof(T).Name} from {operation}.");
    }
}

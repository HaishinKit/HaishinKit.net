using HaishinKit.Codecs;
using HaishinKit.Codecs.VulkanVideo;
using HaishinKit.Streaming;
using System.Runtime.InteropServices;

internal static class HardwareDecoderDrainCheck
{
    [DllImport("hkvulkanav1", EntryPoint = "test_cancel_on_finish")]
    static extern void CancelOnFinish(Action cancel);

    internal static void Run()
    {
        VideoDecoderOutput output = (_, _, _) => throw new IOException("Unexpected picture.");
#if !WINDOWS
        if (OperatingSystem.IsMacOS())
        {
            var registry = new VideoCodecRegistry();
            Check<InvalidDataException, InvalidOperationException>(
                registry.CreateDecoder(VideoStreamCodec.H264AnnexB, output, "video-toolbox"), "VideoToolbox");
            Check<InvalidDataException, InvalidDataException>(
                registry.CreateDecoder(VideoStreamCodec.H264AnnexB, output, "video-toolbox-file"), "VideoToolbox file");
        }
#endif
        Check<IOException, IOException>(new VulkanAv1DecoderFactory().Create(VideoStreamCodec.Av1, output), "Vulkan AV1");

        var cancelled = new CancellationToken(canceled: true);
        using (var decoder = new VulkanAv1Decoder())
        {
            Reject<OperationCanceledException>(() => decoder.Drain(cancelled));
            decoder.Decode([0], TimeSpan.Zero);
            if (decoder.Drain().Count != 0 || decoder.Drain(cancelled).Count != 0)
                throw new IOException("Unexpected Vulkan drain output.");
            Reject<InvalidOperationException>(() => decoder.Decode([0], TimeSpan.Zero));
            decoder.Dispose();
            Reject<ObjectDisposedException>(() => decoder.Drain(cancelled));
            Reject<ObjectDisposedException>(() => decoder.Decode([0], TimeSpan.Zero));
        }
        using (var decoder = new VulkanAv1Decoder())
        {
            // Cancel inside native finish, before the first output poll, with no timer race.
            using var source = new CancellationTokenSource();
            Action cancel = source.Cancel;
            CancelOnFinish(cancel);
            Reject<OperationCanceledException>(() => decoder.Drain(source.Token));
            GC.KeepAlive(cancel);
            if (decoder.Drain().Count != 0) throw new IOException("Retried a cancelled Vulkan drain.");
            Reject<InvalidOperationException>(() => decoder.Decode([0], TimeSpan.Zero));
        }
        using (var decoder = new VulkanAv1Decoder())
        {
            Reject<IOException>(() => decoder.Decode([2], TimeSpan.Zero));
            Reject<InvalidOperationException>(() => decoder.Drain());
        }
        Console.WriteLine("PASS Vulkan AV1 cancellation before and during drain, disposal and independent decode failure.");
    }

    static void Check<TDrain, TReset>(IVideoDecoder decoder, string provider)
        where TDrain : Exception where TReset : Exception
    {
        using (decoder)
        {
            decoder.Drain();
            Ended();
            decoder.Reset();
            decoder.Push([1], TimeSpan.Zero);
            Reject<TDrain>(decoder.Drain);
            Ended();
            Reject<TReset>(decoder.Reset);
            Ended();
            decoder.Reset();
            decoder.Push([0], TimeSpan.Zero);
            decoder.Drain();
            Ended();
        }
        Reject<ObjectDisposedException>(decoder.Drain);
        Reject<ObjectDisposedException>(() => decoder.Push([0], TimeSpan.Zero));
        Reject<ObjectDisposedException>(decoder.Reset);
        Console.WriteLine($"PASS {provider} empty, failed and repeated drain, reset retry, resumed input and disposal.");

        void Ended()
        {
            decoder.Drain();
            Reject<InvalidOperationException>(() => decoder.Push([0], TimeSpan.Zero));
        }
    }

    static void Reject<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T error) when (error.GetType() == typeof(T)) { return; }
        throw new IOException($"Expected {typeof(T).Name}.");
    }
}

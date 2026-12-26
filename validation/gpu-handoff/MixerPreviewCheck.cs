using System.Runtime.CompilerServices;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

internal static partial class FrameLifetimeCheck
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "version")]
    static extern ref long PreviewVersion(VideoPreviewOutput preview);

    static void CheckMixerRace(VideoPreviewOutput preview, byte[] bytes, int width, int height)
    {
        IMediaMixerOutput output = preview;
        for (int i = 0; i < 8; i++)
        {
            bytes.AsSpan().Clear();
            output.OnVideo(default, bytes, width, height);
            output.OnVideo(default, bytes, width, height);
            bytes.AsSpan().Fill(1);
            long before = PreviewVersion(preview);
            var next = Task.Run(() => output.OnVideo(TimeSpan.FromTicks(1), bytes, width, height));
            // Wait for submission to begin, without assuming when the copy finishes.
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref PreviewVersion(preview)) != before, 5000))
                throw new InvalidDataException("Mixer submission did not start.");
            if (i % 2 == 0)
            {
                preview.Clear();
                next.GetAwaiter().GetResult();
                if (preview.TryTake(out _, out _, out _)) throw new InvalidDataException("Late mixer copy undid Clear.");
                continue;
            }
            if (!preview.TryTake(out _, out var frame, out var time) || frame == null || time?.Ticks is not (0 or 1))
                throw new InvalidDataException("Mixer copy hid the pending picture.");
            next.GetAwaiter().GetResult();
            if (frame.Pixels.Span.ContainsAnyExcept((byte)time.Value.Ticks))
                throw new InvalidDataException("Torn pixels during mixer transfer.");
            if (time.Value.Ticks == 0) TakeMixer(preview, 1, width, height);
        }
    }

    static void CheckNoMixerStorage(VideoPreviewOutput preview)
    {
        if (typeof(VideoPreviewOutput).GetField("spareMixer", PrivateInstance)!.GetValue(preview) != null ||
            typeof(VideoPreviewOutput).GetField("pendingMixer", PrivateInstance)!.GetValue(preview) != null)
            throw new InvalidDataException("Preview retained obsolete mixer buffers.");
    }

    static ScreenFrame TakeMixer(VideoPreviewOutput preview, int sequence, int width, int height)
    {
        if (!preview.TryTake(out var native, out var frame, out var time) || native != null || frame == null ||
            time != TimeSpan.FromTicks(sequence) || frame.Width != width || frame.Height != height ||
            frame.Pixels.Length != width * height * 3 / 2 || frame.Pixels.Span.ContainsAnyExcept((byte)sequence) ||
            preview.TryTake(out _, out _, out _))
            throw new InvalidDataException("Expected only the newest mixer picture and its timestamp.");
        return frame;
    }

    static void CheckMixerCpu()
    {
        const int width = 1920, height = 1080;
        var bytes = new byte[width * height * 3 / 2];
        using var preview = new VideoPreviewOutput();
        IMediaMixerOutput output = preview;
        var held = new ScreenFrame[30];
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 60; i++)
        {
            bytes.AsSpan().Fill((byte)i);
            output.OnVideo(TimeSpan.FromTicks(i), bytes, width, height);
            if (i % 2 == 0) held[i / 2 - 1] = TakeMixer(preview, i, width, height);
        }
        long slow = GC.GetAllocatedBytesForCurrentThread() - start;
        preview.Clear();
        output.OnVideo(default, bytes, width, height);
        output.OnVideo(default, bytes, width, height);
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 60; i++)
        {
            bytes.AsSpan().Fill((byte)i);
            output.OnVideo(TimeSpan.FromTicks(i), bytes, width, height);
        }
        long stalled = GC.GetAllocatedBytesForCurrentThread() - start;
        bytes.AsSpan().Clear();
        TakeMixer(preview, 60, width, height);
        // One spare is enough to keep the old picture available throughout a copy.
        if (slow >= (held.Length + 2L) * bytes.Length || stalled >= bytes.Length)
            throw new InvalidDataException($"1080p mixer allocated {slow} B for 60 inputs/30 takes and {stalled} B for 60 replacements.");

        CheckMixerRace(preview, bytes, width, height);
        CheckMixerTransitions(preview, bytes, width, height);
        for (int i = 0; i < held.Length; i++)
            if (held[i].Pixels.Span.ContainsAnyExcept((byte)((i + 1) * 2)))
                throw new InvalidDataException("Transferred mixer pixels changed.");
        Console.WriteLine($"PASS: 1080p mixer allocated {slow} B for 60 inputs/30 takes and {stalled} B for 60 warmed replacements.");
    }

    static void CheckMixerTransitions(VideoPreviewOutput preview, byte[] bytes, int width, int height)
    {
        IMediaMixerOutput output = preview;
        byte[] small = [1, 1, 1, 1, 1, 1];
        output.OnVideo(default, bytes, width, height);
        output.OnVideo(default, bytes, width, height);
        output.OnVideo(TimeSpan.FromTicks(1), small, 2, 2);
        TakeMixer(preview, 1, 2, 2);
        CheckNoMixerStorage(preview);

        output.OnVideo(default, bytes, width, height);
        output.OnVideo(default, bytes, width, height);
        var source = new ScreenFrame(small, 2, 2);
        OnBufferedVideo(preview, source);
        CheckNoMixerStorage(preview);
        var playback = TakeCopy(preview);
        OnBufferedVideo(preview, source); // Re-publish a copy already transferred to the caller.
        for (int i = 2; i <= 5; i++)
        {
            small.AsSpan().Fill((byte)i);
            output.OnVideo(TimeSpan.FromTicks(i), small, 2, 2);
        }
        CheckNoPlaybackStorage(preview);
        OnBufferedVideo(preview, source);
        OnBufferedVideo(preview, source with { });
        output.OnVideo(default, small, 2, 2);
        CheckNoPlaybackStorage(preview);
        preview.Clear();
        CheckNoMixerStorage(preview);
        if (preview.TryTake(out _, out _, out _) || playback.Pixels.Span.ContainsAnyExcept((byte)1))
            throw new InvalidDataException("Clear kept a frame or a mixer reused shared playback pixels.");
        output.OnVideo(default, small, 2, 2);
        output.OnVideo(default, small, 2, 2);
        var state = new State();
        using (var gpu = new Frame(state, VideoSurfaceStorage.IOSurface, VideoLayerFormat.Nv12Bt601))
        {
            preview.SubmitGpuVideo(default, gpu);
            CheckNoMixerStorage(preview);
            long replaced = GpuVideoStatistics.Capture().PreviewReplacements;
            output.OnVideo(default, small, 2, 2);
            if (state.Live != 1 || GpuVideoStatistics.Capture().PreviewReplacements != replaced + 1)
                throw new InvalidDataException("Mixer replacement lost a pending GPU reference.");
        }
        output.OnVideo(default, small, 2, 2);
        preview.Dispose();
        CheckNoMixerStorage(preview);
        output.OnVideo(default, small, 2, 2);
        if (preview.TryTake(out _, out _, out _)) throw new InvalidDataException("Disposed preview kept a mixer frame.");
    }
}

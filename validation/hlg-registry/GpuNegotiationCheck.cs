#if !WINDOWS
using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using static HaishinKit.Streaming.VideoStreamCodec;

internal static class GpuNegotiationCheck
{
    internal static async Task Run(string fixture, Func<RtmpInput, string[]> advertise)
    {
        if (fixture is not ("missing" or "partial" or "legacy" or "hardware" or "no-surface" or "no-next" or "real"))
            throw new ArgumentException("Unknown GPU playback fixture.");
        // Inspect the isolated Linux bridges even on a Mac without a DRM render node.
        var vaapi = typeof(VaapiVideoDecoderFactory).GetMethod("HasPlaybackBridge", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<int, bool>>();
        var nvdec = typeof(NvdecVideoDecoderFactory).GetMethod("HasPlaybackBridge", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<bool>>();
        bool selectable = fixture is "hardware" or "no-surface" or "no-next";
        Check(vaapi(128) == (fixture == "legacy" || selectable) && vaapi(129) == selectable,
            "Unexpected VA-API readback or render node selection support.");
        Check(nvdec() == (fixture == "legacy" || selectable), "Unexpected NVDEC host decoder support.");
        if (!OperatingSystem.IsMacOS() && fixture is not ("missing" or "partial"))
            throw new PlatformNotSupportedException("The positive VideoToolbox fixtures require macOS.");

        bool real = fixture == "real";
        foreach (var codec in new[] { H264AnnexB, HevcAnnexB })
        {
            bool eligible = real || fixture == "hardware" && codec == H264AnnexB;
            var gpu = new GpuPlaybackDecoderFactory(codec);
            Check(!gpu.IsAvailable(Av1) && gpu.IsAvailable(codec) == eligible, $"Unexpected eligibility for {codec}.");
            if (codec == H264AnnexB) CheckSelection();
            var registry = new VideoCodecRegistry { SdrMaximumRetainedBytes = 1024 };
            registry.Register(gpu);
            // Only negotiate AVC/HEVC here. Explicit AV1 defers its device probe until
            // startup, so it cannot open the partial Linux bridges used by this test.
            await using var input = new RtmpInput(registry) { UseVulkanAv1Decoder = OperatingSystem.IsLinux() };
            string fourCc = codec == H264AnnexB ? "avc1" : "hvc1";
            bool advertised = real || fixture == "legacy" || selectable && codec == H264AnnexB;
            Check(advertise(input).Contains(fourCc) == advertised, $"Incorrect {fourCc} advertisement.");
            var next = new DecoderFactory { Codecs = [codec] };
            registry.Register(next);
            Check(advertise(input).Contains(fourCc) && next.Created == 0, "Negotiation lost or started the next registration.");
            CheckSelection();
            if (!eligible)
            {
                using var decoder = registry.CreateDecoder(codec, (_, _, _) => { });
                Check(next.Created == 1, $"The next {codec} registration was skipped.");
            }
        }
        if (OperatingSystem.IsMacOS())
        {
            CheckSelection();
            if (fixture == "no-next")
            {
                var registry = new VideoCodecRegistry { SdrMaximumRetainedBytes = 1024 };
                registry.Register(new GpuPlaybackDecoderFactory(H264AnnexB));
                int delivered = 0;
                using var decoder = registry.CreateDecoder(H264AnnexB, (frame, pts, _) =>
                {
                    Check(frame.Pixels.Length == 6 && pts.Ticks == 123, "Lost the hardware decoder's host picture.");
                    delivered++;
                });
                decoder.Push([0, 0, 0, 1, 0x65, 1], TimeSpan.FromTicks(123));
                decoder.Drain();
                Check(delivered == 1, "The advertised host route did not deliver exactly one picture.");
                CheckHostPlayback(registry, multicast: false);
                CheckHostPlayback(registry, multicast: true);
            }
            if (real)
            {
                foreach (var codec in new[] { H264AnnexB, HevcAnnexB })
                {
                    var registry = new VideoCodecRegistry();
                    registry.Register(new GpuPlaybackDecoderFactory(codec));
                    using var decoder = registry.CreateDecoder(codec, (_, _, _) => { }, "gpu-playback");
                }
            }
            if (fixture == "hardware")
            {
                // The hardware query succeeds for H.264 but initialization of Metal fails.
                var registry = new VideoCodecRegistry();
                registry.Register(new GpuPlaybackDecoderFactory(H264AnnexB));
                ExpectFailure(registry, H264AnnexB);
                Check(!new GpuPlaybackDecoderFactory(H264AnnexB).IsAvailable(H264AnnexB), "Ignored a known Metal failure.");
                ExpectFailure(CodecCapabilities.CreateHardwareDecoderRegistry("video-toolbox", HevcAnnexB, 1024), HevcAnnexB);
            }
        }
        Console.WriteLine($"PASS GPU decoder eligibility, registration order and RTMP negotiation ({fixture})");
    }

    sealed class Clock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    // The no-next bridge marks the first byte of each 2x2 picture with its sequence number.
    private static void CheckHostPlayback(VideoCodecRegistry registry, bool multicast)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var clock = new Clock();
        var type = typeof(PlaybackVideoReader).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
        var sink = Activator.CreateInstance(type, [48000, 2, clock])!;
        type.GetMethod("AddAudio")!.Invoke(sink, [TimeSpan.FromTicks(1), new short[192000]]);
        var queue = type.GetMethod("QueueVideo", hidden)!.CreateDelegate<VideoDecoderOutput>(sink);
        var read = type.GetMethod("ReadVideo", hidden)!.CreateDelegate<Func<PlaybackVideoReader, ScreenFrame>>(sink);
        var reader = new PlaybackVideoReader();
        List<ScreenFrame> kept = [];
        VideoDecoderOutput retain = (frame, _, _) => kept.Add(frame);
        // The last delegate target alone must not enable reuse on a multicast output.
        using var decoder = registry.CreateDecoder(H264AnnexB, multicast ? retain + queue : queue);
        ReadOnlyMemory<byte> first = default;
        for (int i = 0; i < 48; i++)
        {
            decoder.Push([0, 0, 0, 1, 0x65, 1], TimeSpan.FromTicks(1 + i * 333333L));
            if (i < 12) continue;
            var picture = read(reader);
            Check(picture.Pixels.Span[0] == i - 11, "Lost a host picture or changed its presentation order.");
            if (i == 12) first = picture.Pixels;
            else Check(first.Equals(picture.Pixels) == !multicast, "Unexpected host picture reuse.");
            clock.Ticks += 333333;
        }
        decoder.Drain();
        decoder.Reset();
        if (multicast) Check(kept.Count == 48 && kept.Select((frame, i) => frame.Pixels.Span[0] == i + 1).All(ok => ok),
            "The decoder overwrote a picture held by another callback.");
    }

    private static void CheckSelection() =>
        Check(!GpuVideoDevices.TrySelect("missing:test-device", out var error) &&
            error is { Reason: not GpuVideoFailure.SelectionLocked }, "Playback eligibility locked GPU selection.");

    private static void ExpectFailure(VideoCodecRegistry registry, VideoStreamCodec codec)
    {
        var next = new DecoderFactory { Codecs = [codec] };
        registry.Register(next);
        try { using var decoder = registry.CreateDecoder(codec, (_, _, _) => { }); }
        catch (NotSupportedException) when (next.Probes == 0) { return; }
        throw new InvalidOperationException($"Lost {codec} initialization failure.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
#endif

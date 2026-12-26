using System.Reflection;
using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static class DxgiHlgCheck
{
    // Same 160x96 single-frame clips as the VA-API and VideoToolbox validation.
    static readonly byte[] Hlg = Convert.FromBase64String("EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4=");
    static readonly byte[] Sdr = Convert.FromBase64String("EgAKCgAAAAO0/fNr5AEyHxAAgCAAAIAAILRKKCMC+KFUnUX8tz0MGlmSJlZ4JWA=");
    // One 160x96 x265 Main10 picture with limited-range BT.2020 HLG VUI.
    static readonly byte[] HevcHlg = Convert.FromBase64String("AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHpWYCQAAAAFCAQECIAAAAwCQAAADAAADAB6gFCBhNllZpJMrwFqEiQSCAAADAAIAAAMAPBAAAAABRAHBcrRiQAAAASgBrwhRYfnul3+Mn+DZSvxb+fyupX4gqrJziA==");

    public static void Run()
    {
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.MediaFoundation.HlgP010Decoder", true)!;
        using var decoder = (IVideoDecoder)RuntimeHelpers.GetUninitializedObject(type);
        var validate = type.GetMethod("ValidateAv1", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ReadOnlySpan<byte>>>(decoder);
        // Temporal delimiter alone has no sequence header.
        byte[] delimiter = [0x12, 0];
        validate(Hlg);
        validate(delimiter);
        try { validate(Sdr); throw new IOException("Accepted an SDR format change."); }
        catch (NotSupportedException) { }
        validate(Hlg);
        decoder.Reset();
        try { validate(delimiter); throw new IOException("AV1 sequence configuration survived reset."); }
        catch (InvalidDataException) { }
        try { CodecCapabilities.CreateDxgiHlgPlaybackRegistry(null!, VideoStreamCodec.Av1, 1); throw new IOException("Null device accepted."); }
        catch (ArgumentNullException) { }
        CheckHevcConfiguration();
        CheckProbeSharing(VideoStreamCodec.Av1, VideoStreamCodec.HevcAnnexB);
        CheckProbeSharing(VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1);
        Console.WriteLine("PASS: AV1 Main10 HLG sequence, SDR rejection, reset and isolated HEVC/AV1 DXGI probes.");
    }

    // Inspect the borrowed devices before opening a driver, including on non-Windows hosts.
    public static void CheckPublishing(DxgiVideoDevice device)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        const VideoStreamCodec hevc = VideoStreamCodec.HevcAnnexB;
        var hardware = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.VideoHardware", true)!;
        var current = hardware.GetProperty("Current", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        var bind = hardware.GetMethod("BindPublishingEncoder", hidden)!
            .CreateDelegate<Func<string, VideoStreamCodec, bool, VideoCodecRegistry, IVideoEncoderFactory>>(current);
        static void Check(IVideoEncoderFactory factory, string identifier, DxgiVideoDevice expected, bool fallback = false)
        {
            var type = factory.GetType();
            var borrowed = type.GetFields(hidden).Single(f => f.FieldType == typeof(DxgiVideoDevice)).GetValue(factory);
            if (factory.Identifier != identifier || borrowed != expected || factory is MediaFoundationHlgEncoderFactory &&
                ((bool)type.GetProperty("RequireHardwareMft", hidden)!.GetValue(factory)! == fallback ||
                 (bool)type.GetField("allowHostFallback", hidden)!.GetValue(factory)! != fallback))
                throw new IOException($"Incorrect factory, shared device or fallback policy for {identifier}.");
        }

        const string mf = "media-foundation-hevc-hlg";
        using var receiver = new HlgVideoOutput(16, 16, VideoCompositorMode.Cpu, device);
        using var pinned = new HlgVideoOutput(16, 16, hevc, VideoCompositorMode.Cpu, "media-foundation", device);
        foreach (var output in new[] { receiver, pinned })
        {
            var encoders = typeof(VideoCodecRegistry).GetField("encoders", hidden)!.GetValue(output.Registry)!;
            var factory = encoders.GetType().GetMethod("Find", hidden)!.Invoke(encoders, [mf]);
            Check((MediaFoundationHlgEncoderFactory)factory!, mf, device, fallback: output == receiver);
        }
        var source = new VideoCodecRegistry { PublishingDevice = device };
        foreach (var backend in new[] { "nvenc", "media-foundation" })
        {
            var sdr = bind(backend, hevc, false, source);
            if (!sdr.Codecs.Contains(VideoStreamCodec.H264AnnexB) || !sdr.Codecs.Contains(hevc) ||
                sdr.Codecs.Contains(VideoStreamCodec.Av1) != (backend == "nvenc"))
                throw new IOException($"Incorrect shared {backend} codec selection.");
            Check(sdr, backend == "nvenc" ? "media-foundation-nvenc" : "media-foundation-hardware", device);
            Check(bind(backend, hevc, true, receiver.Registry), backend == "nvenc" ? "nvenc-hevc-hlg" : mf, device);
        }
        var other = (DxgiVideoDevice)RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        using var av1 = new HlgVideoOutput(16, 16, VideoStreamCodec.Av1, VideoCompositorMode.Cpu, null, other);
        Check(bind("nvenc", VideoStreamCodec.Av1, true, av1.Registry), "nvenc-av1-hlg", other);
        Check(bind("nvenc", hevc, true, receiver.Registry), "nvenc-hevc-hlg", device);
        Console.WriteLine("PASS: borrowed SDR and HLG publishing devices and HEVC host fallback");
    }

    static void CheckHevcConfiguration()
    {
        // Exercise both Windows routes before the first picture opens the MFT.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
        var device = (DxgiVideoDevice)RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        const VideoStreamCodec codec = VideoStreamCodec.HevcAnnexB;
        var registries = new List<VideoCodecRegistry> { new(),
            CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, 1) };
        if (OperatingSystem.IsWindows())
            registries.Add(CodecCapabilities.CreateHlgDecoderRegistry("media-foundation", codec));
        foreach (var registry in registries)
        {
            var receiver = RuntimeHelpers.GetUninitializedObject(type);
            type.GetField("<hlg>P", flags)!.SetValue(receiver, true);
            type.GetField("<videoCodecs>P", flags)!.SetValue(receiver, registry);
            var read = type.GetMethod("ReadHevcConfiguration", flags)!.CreateDelegate<Action<ReadOnlySpan<byte>>>(receiver);
            var config = new byte[23];
            config[0] = config[16] = 1;
            config[1] = config[17] = config[18] = 2;
            read(config);
            foreach (int index in new[] { 1, 16, 17, 18 })
            {
                var invalid = config.ToArray();
                invalid[index] = 0;
                try { read(invalid); throw new IOException("Invalid HEVC HLG configuration accepted."); }
                catch (NotSupportedException) { }
            }
        }
        Console.WriteLine("PASS: default and selected DXGI HEVC HLG require Main10 4:2:0.");
    }

    static void CheckProbeSharing(VideoStreamCodec codec, VideoStreamCodec otherCodec)
    {
        // Use identity-only keys and an unfinished task, without opening a device or MFT.
        var device = (DxgiVideoDevice)RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        var other = (DxgiVideoDevice)RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        var first = CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, 1).HlgDecoder!;
        var retry = CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, 2).HlgDecoder!;
        var separate = CodecCapabilities.CreateDxgiHlgPlaybackRegistry(other, codec, 1).HlgDecoder!;
        var different = CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, otherCodec, 1).HlgDecoder!;
        if (!first.Codecs.SequenceEqual([codec]) || first.IsAvailable(otherCodec) ||
            first.Identifier == different.Identifier || !first.Identifier.StartsWith("media-foundation-"))
            throw new IOException("Media Foundation selection leaked into another codec.");
        try { using var wrong = first.Create(otherCodec, (_, _, _) => { }); throw new IOException("Wrong codec accepted."); }
        catch (NotSupportedException) { }
        try { CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, VideoStreamCodec.H264AnnexB, 1); throw new IOException("H.264 HLG accepted."); }
        catch (NotSupportedException) { }
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = first.GetType();
        var owner = type.GetFields(flags).Single(f => f.FieldType == type);
        var shared = owner.GetValue(first);
        if (shared == null || !ReferenceEquals(shared, owner.GetValue(retry)) ||
            ReferenceEquals(shared, owner.GetValue(different)) || ReferenceEquals(shared, owner.GetValue(separate)) || ReferenceEquals(first, retry))
            throw new IOException("HLG probe ownership must be per codec and device, with independent receiver settings.");
        var pending = new TaskCompletionSource<bool>();
        type.GetField("pending", flags)!.SetValue(shared, pending.Task);
        var probe = type.GetMethod("ProbeForSession", flags)!;
        if (!ReferenceEquals(probe.Invoke(first, null), pending.Task) ||
            !ReferenceEquals(probe.Invoke(retry, null), pending.Task))
            throw new IOException("A retry did not reuse the pending HLG probe.");
        pending.SetResult(true);
    }

    public static void RunGpu(DxgiVideoDevice device, VideoStreamCodec codec)
    {
        var packet = codec == VideoStreamCodec.Av1 ? Hlg : HevcHlg;
        if (!CodecCapabilities.ProbeHlgDecoder(codec, "media-foundation").Available)
            throw new IOException($"Media Foundation {codec} probe failed.");
        const int width = 160, height = 96;
        int count = 0;
        var pts = TimeSpan.FromTicks(123);
        DxgiP010Frame? retained = null;
        var pixels = new byte[width * height * 3];
        try
        {
            using (var direct = VideoCodec.CreateGpuDecoder(device, codec, (frame, time, duration) =>
            {
                if (frame is not DxgiP010Frame image || !image.IsOnDevice(device) ||
                    image.Width != width || image.Height != height || time != pts || duration <= TimeSpan.Zero)
                    throw new IOException($"Unexpected {codec} HLG picture.");
                retained?.Dispose();
                retained = image.Retain();
                count++;
            }, hlg: true))
            {
                for (int i = 0; i < 2; i++)
                {
                    if (i != 0) direct.Reset();
                    direct.Push(packet, pts);
                    direct.Drain();
                    if (count != i + 1) throw new IOException("Expected one P010 picture per drain.");
                }
            }
            if (retained == null || !retained.TryCopyTo(pixels)) throw new IOException($"{codec} readback failed.");
        }
        finally { retained?.Dispose(); }

        foreach (bool native in new[] { true, false })
        {
            var registry = native ? CodecCapabilities.CreateDxgiHlgPlaybackRegistry(device, codec, 1)
                : CodecCapabilities.CreateHlgDecoderRegistry("media-foundation", codec);
            if (!registry.HlgDecoder!.IsAvailable(codec) || registry.Factories.Count != 0)
                throw new IOException($"Unexpected {codec} HLG registry.");
            int received = 0;
            using var player = registry.HlgDecoder.Create(codec, (picture, time, period) =>
            {
                var layer = new VideoLayer(picture.Pixels, width, height, 0, 0, width, height) { Format = picture.Format };
                using var frame = GpuPlaybackDecoderFactory.Retain(layer);
                if (picture.Format != VideoLayerFormat.P010HlgBt2020 || time != pts || period <= TimeSpan.Zero ||
                    (native ? frame is not DxgiP010Frame image || !image.IsOnDevice(device) : frame != null) ||
                    !picture.Pixels.Span.SequenceEqual(pixels))
                    throw new IOException($"Unexpected {codec} HLG playback or pixels.");
                received++;
            });
            player.Push(packet, pts);
            player.Drain();
            if (received != 1) throw new IOException($"Expected one {codec} playback picture.");
        }
        Console.WriteLine($"PASS: {codec} HLG DXGI direct/retained/host frames, reset and drain.");
    }
}

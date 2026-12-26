using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using System.Runtime.InteropServices;
#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#else
using HaishinKit.Codecs.Linux;
#endif

static class NvencInputCheck
{
    const int Width = 640, Height = 368, Area = Width * Height;
    const long Duration = TimeSpan.TicksPerSecond / 30;

    public static void Routes()
    {
#if WINDOWS
        // Inspect registration only, without opening D3D11 or an encoder.
        var device = (DxgiVideoDevice)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
        if (!new MediaFoundationNvencEncoderFactory(device).Codecs.SequenceEqual([VideoStreamCodec.Av1]) ||
            !new MediaFoundationNvencEncoderFactory(device, includeH264AndHevc: true).Codecs.ToHashSet()
                .SetEquals([VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1]))
            throw new InvalidDataException("Unexpected device-bound NVENC codec registration.");
#endif
        // Check all OS routes even on hosts without a compatible graphics adapter.
        var ctor = typeof(GpuVideoCapabilities).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [typeof(VideoSurfaceStorage), typeof(int), typeof(bool)], null)!;
        foreach (var storage in Enum.GetValues<VideoSurfaceStorage>())
        {
            var caps = (GpuVideoCapabilities)ctor.Invoke([storage, 1, false]);
            var expected = storage is VideoSurfaceStorage.DxgiTexture or VideoSurfaceStorage.DmaBuf;
            foreach (var codec in Enum.GetValues<VideoStreamCodec>())
            {
                bool annexB = codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB;
                bool sdr = expected && (annexB || codec == VideoStreamCodec.Av1);
                bool hlg = expected && codec is VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1;
                bool reorder = expected && annexB && CodecCapabilities.GetBFrameEncoder(codec, "nvenc") != null;
                if (caps.SupportsDecoderRoute(codec, "nvdec") != sdr ||
                    caps.SupportsEncoderRoute(codec, "nvenc") != sdr ||
                    caps.SupportsHlgEncoderRoute(codec, "nvenc") != hlg ||
                    caps.SupportsEncoderRoute(codec, "nvenc", 1) != reorder ||
                    caps.SupportsEncoderRoute(codec, "nvenc", 4) != reorder ||
                    caps.SupportsEncoderRoute(codec, "nvenc", 5) ||
                    caps.SupportsEncoderRoute(codec, "nvenc", -1) ||
                    codec == VideoStreamCodec.Av1 && (caps.SupportsEncoderRoute(codec) || caps.SupportsHlgEncoderRoute(codec)))
                    throw new InvalidDataException($"Unexpected NVENC or NVDEC route for {codec} on {storage}.");
            }
        }
        Console.WriteLine("PASS: explicit H.264/HEVC/AV1 NVENC SDR/HLG routes, NVDEC SDR routes and B-frame guards");
    }

    public static void Run(bool av1)
    {
        var codec = av1 ? VideoStreamCodec.Av1 : VideoStreamCodec.HevcAnnexB;
        var settings = new VideoEncoderSettings(Width, Height, 30, 1200000);
#if WINDOWS
        using var device = new DxgiVideoDevice();
        GpuVideoFrame Upload(bool hlg, byte[] pixels) => hlg
            ? device.UploadP010(Width, Height, pixels) : device.UploadNv12(Width, Height, pixels);
        var factory = new MediaFoundationNvencEncoderFactory(device, includeH264AndHevc: !av1);
        using var output = new HlgVideoOutput(Width, Height, codec, VideoCompositorMode.Auto, "nvenc", device);
#else
        using var sdrPool = new DmaBufUploader(Width, Height);
        using var hdrPool = new DmaBufUploader(Width, Height, VideoLayerFormat.P010HlgBt2020);
        GpuVideoFrame Upload(bool hlg, byte[] pixels) => (hlg ? hdrPool : sdrPool).Upload(pixels);
        var factory = new LinuxHardwareVideoEncoderFactory("nvenc") { PreferDmaBuf = true };
        using var output = new HlgVideoOutput(Width, Height, codec, VideoCompositorMode.Auto, "nvenc");
#endif
        var registry = new VideoCodecRegistry();
        registry.RegisterEncoder(factory);
        foreach (var sdrCodec in av1 ? new[] { codec } : [VideoStreamCodec.H264AnnexB, codec])
        {
            using (var encoder = registry.CreateEncoder(sdrCodec, settings, factory.Identifier))
                Verify(sdrCodec, encoder, Upload, false);
            if (av1) continue;
            using var reordered = registry.CreateEncoder(sdrCodec, settings with { MaxBFrames = 2 }, factory.Identifier);
            Verify(sdrCodec, reordered, Upload, false, reordered: true);
        }
        using (var encoder = output.Registry.CreateEncoder(codec, settings))
        {
            if (av1 && (encoder.ReadSequenceHeader() is not { Length: > 4 } config || config[0] != 0x81 || (config[2] & 64) == 0))
                throw new InvalidDataException("Missing Main10 AV1 configuration.");
            Verify(codec, encoder, Upload, true);
        }
        Console.WriteLine($"PASS: {(av1 ? "AV1" : "H.264/HEVC")} NVENC GPU input, host fallback, keyframes and timestamps");
    }

    // The two halves have distinct chroma and the host frame inverts them.
    // Allow compression noise while detecting stale pictures and UV swaps.
    static byte[] Pattern(bool hlg, int number, bool host = false)
    {
        var bytes = new byte[Area * 3 / (hlg ? 1 : 2)];
        for (int i = 0; i < Area * 3 / 2; i++)
        {
            bool right = (i % Width >= Width / 2) != host;
            int value = i < Area ? (right ? 164 : 84) : (right == ((i & 1) == 0) ? 104 : 152);
            // Five 32x32 luma blocks identify every picture in the 26-frame reorder test.
            if (i / Width < 32 && i % Width < 5 * 32)
                value = (number & (1 << (i % Width / 32))) == 0 ? 48 : 208;
            if (hlg) MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan())[i] = (ushort)(value << 8);
            else bytes[i] = (byte)value;
        }
        return bytes;
    }

    static void Verify(VideoStreamCodec codec, IVideoEncoder encoder, Func<bool, byte[], GpuVideoFrame> upload,
        bool hlg, bool reordered = false)
    {
        using var wrong = upload(!hlg, Pattern(!hlg, 0));
        if (encoder is not IGpuVideoEncoder gpu || gpu.CanEncode(wrong))
            throw new InvalidOperationException($"Expected NVENC GPU encoder rejecting {wrong.Format}.");
        int count = reordered ? 26 : 3;
        int force = reordered ? 9 : 2;
        int decoded = 0;
        var decoderFactory = new NvdecVideoDecoderFactory(hlg);
        using var decoder = decoderFactory.IsAvailable(codec) ? decoderFactory.Create(codec, (picture, _, _) =>
        {
            var reference = Pattern(hlg, decoded, host: decoded % 4 == 1);
            if (picture.Width != Width || picture.Height != Height || picture.Pixels.Length != reference.Length)
                throw new InvalidDataException("Invalid NVDEC output layout.");
            var data = picture.Pixels.Span;
            for (int bit = 0; bit < 5; bit++)
            {
                int sample = 16 * Width + bit * 32 + 16;
                int i = hlg ? 2 * sample + 1 : sample;
                if ((data[i] >= 128) != ((decoded & (1 << bit)) != 0))
                    throw new InvalidDataException($"Out-of-order {codec} frame {decoded}, marker bit {bit}.");
            }
            foreach (int x in new[] { Width / 4, 3 * Width / 4 })
            foreach (int sample in new[] { Area / 2 + x, Area + Area / 4 + x, Area + Area / 4 + x + 1 })
            {
                int i = hlg ? 2 * sample + 1 : sample;
                if (Math.Abs(data[i] - reference[i]) > 10)
                    throw new InvalidDataException($"Stale or incorrect {codec} frame {decoded}, sample {sample}.");
            }
            decoded++;
        }) : null;
        var packets = new List<EncodedSample>();
        var times = Enumerable.Range(0, count).Select(i => 123 + i * Duration).ToArray();
        for (int i = 0; i < count; ++i)
        {
            if (i == force) encoder.RequestKeyFrame();
            using var frame = upload(hlg, Pattern(hlg, i));
            if (!gpu.CanEncode(frame)) throw new InvalidOperationException("NVENC lost direct input.");
            // Occasionally discard a prepared slot and submit bytes instead.
            packets.AddRange(i % 4 == 1 ? encoder.Encode(Pattern(hlg, i, host: true), times[i], Duration)
                : gpu.EncodeGpu(frame, times[i], Duration));
            if (!reordered && packets.Count != i + 1) throw new InvalidDataException("Unexpected delayed output.");
        }
        packets.AddRange(encoder.Drain());
        var pts = packets.Select(p => p.Timestamp).ToArray();
        if (encoder.Drain().Count != 0 || !pts.Order().SequenceEqual(times) || pts.SequenceEqual(times) == reordered ||
            packets.Any(p => p.Data.Length == 0 || p.DecodeTimestamp.HasValue == reordered) ||
            packets[0].IsKeyFrame != true || packets.Single(p => p.Timestamp == times[force]).IsKeyFrame != true)
            throw new InvalidDataException($"Invalid NVENC {codec} keyframes, timestamps or drain.");
        var uploads = GpuVideoStatistics.Capture().FrameUploads;
        try
        {
            encoder.Encode(Pattern(hlg, 0), 0, Duration);
            throw new InvalidDataException("NVENC accepted input after drain.");
        }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException) { }
        if (GpuVideoStatistics.Capture().FrameUploads != uploads)
            throw new InvalidDataException("NVENC uploaded a picture after drain.");
        if (decoder == null) Console.WriteLine($"SKIP: NVDEC unavailable for {codec} pixel checks.");
        else
        {
            foreach (var packet in packets) decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
            decoder.Drain();
            if (decoded != count) throw new InvalidDataException($"Missing {codec} decoded frames.");
        }
    }
}

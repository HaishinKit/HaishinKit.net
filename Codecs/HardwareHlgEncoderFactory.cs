using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

// Claim the selected P010 route before opening a device. Never let failures select an SDR encoder.
internal sealed class HardwareHlgEncoderFactory(string backend, VideoStreamCodec selected) : IVideoEncoderFactory
{
#if WINDOWS
    internal DxgiVideoDevice? Device { get; init; }
#endif
    private bool ReopensOnRateChange => backend == "vaapi";
    public string Identifier => $"{backend}-{(selected == VideoStreamCodec.Av1 ? "av1" : "hevc")}-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [selected];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => codec == selected;

    private INativeHardwareEncoder Open(VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.MaxBFrames != 0 || settings.H264Profile != null || settings.H264Level != null ||
            settings.Width is < 16 or > 8192 || settings.Height is < 16 or > 8192 ||
            ((settings.Width | settings.Height) & 1) != 0 || settings.FrameRate is < 1 or > 240 ||
            settings.Bitrate <= 0 || settings.GopSize is 0 or > int.MaxValue)
            throw new NotSupportedException($"Unsupported {Identifier} encoder settings.");
        return backend switch
        {
#if WINDOWS
            "nvenc" when Device != null &&
                NativeHardwareVideoEncoder.TryCreateDxgi(Device, settings, selected, hlg: true) is { } native => native,
#endif
            "nvenc" => NativeHardwareVideoEncoder.CreateNvencHlg(selected, settings),
#if !WINDOWS
            "vaapi" => Linux.VaapiVideoEncoder.CreateHlg(selected, settings),
#endif
            _ => throw new PlatformNotSupportedException(Identifier)
        };
    }

    // AV1 RTMP needs av1C before publishing. Close the probe before reserving the live GPU session.
    internal byte[] ProbeAv1(VideoEncoderSettings settings)
    {
        using var probe = Open(settings);
        var packets = probe.Encode(HlgVideoOutput.BlackFrame(settings), 0, TimeSpan.TicksPerSecond / settings.FrameRate);
        var key = packets.Concat(probe.Drain()).FirstOrDefault(packet => packet.IsKeyFrame == true)
            ?? throw new NotSupportedException("The selected encoder did not return an AV1 HLG keyframe.");
        return Configuration(Av1HardwareFormat.Sequence(key.Data, out _), settings);
    }

    static byte[] Configuration(ReadOnlySpan<byte> sequence, VideoEncoderSettings settings)
    {
        var format = Av1HardwareFormat.Parse(sequence, hlg: true);
        if (format.Width != settings.Width || format.Height != settings.Height)
            throw new NotSupportedException("Unexpected AV1 HLG frame size.");
        return format.Config;
    }

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (codec != selected) throw new NotSupportedException(Identifier);
        if (codec == VideoStreamCodec.HevcAnnexB) return Open(settings);
        byte[] config = ProbeAv1(settings);
        return new Av1Encoder(this, Open(settings), settings, config);
    }

    sealed class Av1Encoder(HardwareHlgEncoderFactory factory, INativeHardwareEncoder encoder, VideoEncoderSettings settings, byte[] config) : IVideoEncoder, IBufferedVideoEncoder, IGpuVideoEncoder, IBufferedGpuVideoEncoder, IVideoEncoderWrapper
    {
        bool first = true;
        IVideoEncoder IVideoEncoderWrapper.InnerEncoder => encoder;
        public byte[] ReadSequenceHeader()
        {
            encoder.Check(allowDrained: true);
            return config.ToArray();
        }
        public int SetTargetBitrate(int bitrate)
        {
            // VA-API reopens its encoder. Check the new level/tier before it flushes the live session.
            if (factory.ReopensOnRateChange && bitrate != settings.Bitrate)
            {
                encoder.Check();
                var next = settings with { Bitrate = bitrate };
                if (!factory.ProbeAv1(next).AsSpan(0, 4).SequenceEqual(config.AsSpan(0, 4)))
                    throw new NotSupportedException("The requested bitrate would change the advertised AV1 format.");
            }
            int applied = encoder.SetTargetBitrate(bitrate);
            settings = settings with { Bitrate = applied };
            return applied;
        }
        public void RequestKeyFrame() => encoder.RequestKeyFrame();
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame, long time, long duration) =>
            Validate(encoder.Encode(frame, time, duration));
        public void EncodeInto(ReadOnlySpan<byte> frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            if (writer.Buffer is { } batch && encoder is IBufferedVideoEncoder buffered)
            {
                int start = batch.Count;
                buffered.EncodeInto(frame, time, duration, ref writer);
                for (int i = start; i < batch.Count; i++)
                    ValidatePacket(batch[i].Data.Span, batch[i].IsKeyFrame);
                return;
            }
            foreach (var packet in Encode(frame, time, duration))
                writer.Add(packet.Data, packet.Timestamp, packet.DecodeTimestamp, packet.IsKeyFrame);
        }

        public bool CanEncode(GpuVideoFrame frame) => encoder is IGpuVideoEncoder gpu && gpu.CanEncode(frame);

        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration) =>
            encoder is IGpuVideoEncoder gpu ? Validate(gpu.EncodeGpu(frame, time, duration))
                : throw new NotSupportedException("GPU input unavailable for this AV1 HLG encoder.");

        public void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            if (writer.Buffer is { } batch && encoder is IBufferedGpuVideoEncoder buffered)
            {
                int start = batch.Count;
                buffered.EncodeGpuInto(frame, time, duration, ref writer);
                for (int i = start; i < batch.Count; i++)
                    ValidatePacket(batch[i].Data.Span, batch[i].IsKeyFrame);
                return;
            }
            foreach (var packet in EncodeGpu(frame, time, duration))
                writer.Add(packet.Data, packet.Timestamp, packet.DecodeTimestamp, packet.IsKeyFrame);
        }

        public IReadOnlyList<EncodedSample> Drain() => Validate(encoder.Drain());
        public void Dispose() => encoder.Dispose();

        IReadOnlyList<EncodedSample> Validate(IReadOnlyList<EncodedSample> packets)
        {
            foreach (var packet in packets)
                ValidatePacket(packet.Data, packet.IsKeyFrame == true);
            return packets;
        }

        void ValidatePacket(ReadOnlySpan<byte> data, bool key)
        {
            if (first && !key)
                throw new InvalidDataException("AV1 HLG must start with a keyframe.");
            if (key)
            {
                var sequence = Av1HardwareFormat.Sequence(data, out _);
                if ((first || !sequence.IsEmpty) &&
                    !Configuration(sequence, settings).AsSpan(0, 4).SequenceEqual(config.AsSpan(0, 4)))
                    throw new InvalidDataException("The live AV1 format differs from the advertised configuration.");
            }
            first = false;
        }
    }
}

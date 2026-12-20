using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer;

/// <summary>Additional encoding at half the width and height of the preceding layer (rounded down to even).</summary>
public sealed record VideoRendition(byte TrackId, int Bitrate);

/// <summary>Additional mono soundtrack sourced from a zero-based PCM channel.</summary>
public sealed record AudioChannelTrack(byte TrackId, int Channel, int Bitrate, string? Language = null);

public sealed partial class MediaMixerOutput
{
    private readonly AdditionalTracks? extra;

    private readonly TrackMeters? meters;

    private sealed class VideoLayerEncoder(byte id, IVideoEncoder encoder, int width, int height, byte[]? buffer)
    {
        public readonly byte Id = id;
        public readonly IVideoEncoder Encoder = encoder;
        public readonly int Width = width, Height = height;
        public readonly byte[]? Buffer = buffer;
    }

    private sealed class AudioInput(byte id, IAudioEncoder encoder, int channel, short[] frame, int channels, int lookahead)
    {
        public readonly byte Id = id;
        public readonly IAudioEncoder Encoder = encoder;
        public readonly int Channel = channel;
        public readonly short[] Frame = frame;
        public int Buffered;
        public TimeSpan Origin;
        public long PacketSample;
        public bool HasAudio;
        // Timing was validated at startup. A failed encoder may no longer expose its properties.
        public readonly int Channels = channels, SamplesPerFrame = frame.Length / channels, Lookahead = lookahead;
    }

    private sealed class AdditionalTracks(bool isolate) : IDisposable
    {
        public readonly bool Isolate = isolate;
        public readonly List<VideoLayerEncoder> Videos = [];
        public readonly List<AudioInput> Audio = [];
        public readonly GpuVideoScaler Scaler = new();
        public byte[]? Readback;
        public Dictionary<byte, Func<byte[]>>? H264Probes;

        public void Dispose()
        {
            Exception? failure = null;
            void Release(IDisposable encoder)
            {
                try { encoder.Dispose(); }
                catch (Exception error) { failure ??= error; }
            }
            foreach (var item in Videos) Release(item.Encoder);
            foreach (var item in Audio) Release(item.Encoder);
            Release(Scaler);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private IVideoEncoder OpenEncoder(MediaMixerEncoding settings, int width, int height, int bitrate,
        VideoCodecRegistry registry, bool allowHardware, out string? selected, out Func<byte[]>? h264Probe, out byte[]? liveHeader)
    {
        selected = null;
        h264Probe = null;
        liveHeader = null;
        var options = new VideoEncoderSettings(width, height, settings.FrameRate, bitrate)
        {
            GopSize = settings.GopSize, H264Profile = settings.H264Profile, H264Level = settings.H264Level,
            MaxBFrames = settings.MaxBFrames
        };
        IVideoEncoder? automatic = null;
        if (allowHardware && settings.PreferHardware && settings.VideoEncoderIdentifier == null &&
            settings.MaxBFrames == 0 && registry.CanSelectHardware(settings.VideoCodec))
        {
            automatic = CodecCapabilities.TryOpenPublishingHardware(registry, settings.VideoCodec, options,
                registry.AutomaticHlgOutput != null, cancellation, out selected, out var header, out liveHeader);
            if (header != null) h264Probe = () => header;
        }
        if (automatic != null) return new VideoCodec(automatic);
        var encoder = new VideoCodec(registry.CreateEncoder(settings.VideoCodec, options,
            settings.VideoEncoderIdentifier, out var registration));
        if (settings.VideoCodec == VideoStreamCodec.H264AnnexB && registration != null &&
            registry.IsHardwareEncoder(registration))
            h264Probe = () => H264Configuration.Read(options, registry, registration);
        return encoder;
    }

    private StreamPublishFormat OpenTracks(StreamPublishFormat primary, MediaMixerEncoding settings,
        VideoCodecRegistry registry, AudioCodecRegistry? audioRegistry)
    {
        var videos = new List<VideoTrackFormat>();
        var sounds = new List<AudioTrackFormat>();
        int width = mixer.Width, height = mixer.Height;
        foreach (var layer in settings.VideoRenditions)
        {
            cancellation.ThrowIfCancellationRequested();
            width = (width / 2) & ~1;
            height = (height / 2) & ~1;
            AddVideo(layer.TrackId, width, height, layer.Bitrate, true);
        }
        foreach (var input in settings.VideoInputs)
            AddVideo(input.TrackId, input.Width, input.Height, input.Bitrate, false);

        void AddVideo(byte id, int w, int h, int bitrate, bool rendition)
        {
            cancellation.ThrowIfCancellationRequested();
            if (w < 2 || h < 2 || ((w | h) & 1) != 0 || bitrate <= 0 || id == 0 ||
                videos.Any(v => v.TrackId == id))
                throw new ArgumentException("Invalid mixer video track.");
            int size = checked(w * h * 3 / 2);
            byte[]? buffer = rendition ? new byte[size] : null;
            var encoder = OpenEncoder(settings, w, h, bitrate, registry, true,
                out var selected, out var probe, out var live);
            extra!.Videos.Add(new(id, encoder, w, h, buffer));
            var header = selected == null ? encoder.ReadSequenceHeader() : live;
            if (probe != null) (extra.H264Probes ??= []).Add(id, probe);
            var format = primary.Video with { Width = w, Height = h, DecoderConfiguration = header ?? [] };
            videos.Add(new(id, format, bitrate, SimulcastOf: rendition ? (byte)0 : null));
        }

        foreach (var track in settings.AudioChannelTracks)
        {
            if ((uint)track.Channel >= pcm.Channels) throw new ArgumentException("Invalid mixer audio channel.");
            AddAudio(track.TrackId, track.Channel, track.Bitrate, track.Language);
        }
        foreach (var track in settings.AudioMixTracks)
            AddAudio(track.TrackId, -1, track.Bitrate, track.Language);

        void AddAudio(byte id, int channel, int bitrate, string? language)
        {
            cancellation.ThrowIfCancellationRequested();
            if (bitrate <= 0 || id == 0 || sounds.Any(a => a.TrackId == id))
                throw new ArgumentException("Invalid mixer audio track.");
            int channels = channel < 0 ? 2 : 1;
            var samples = new short[checked(audio!.SamplesPerFrame * channels)];
            var encoder = AudioCodec.CreateEncoder(settings.AudioCodec, new(pcm.SampleRate, channels, bitrate), audioRegistry);
            extra!.Audio.Add(new(id, encoder, channel, samples, channels, mainAudio!.Lookahead));
            var format = encoder.GetStreamFormat();
            if (encoder.Lookahead != audio.Lookahead || encoder.SamplesPerFrame != audio.SamplesPerFrame ||
                format.Channels != channels || format.SampleRate != pcm.SampleRate || format.Codec != settings.AudioCodec ||
                format.DecoderConfiguration.IsEmpty)
                throw new NotSupportedException("Additional audio must share the main audio clock and frame boundaries.");
            sounds.Add(new(id, format, bitrate, language));
        }
        return (primary with { AdditionalVideoTracks = videos.AsReadOnly(), AdditionalAudioTracks = sounds.AsReadOnly() }).ValidateTracks();
    }

    private VideoLayerEncoder? FindVideo(byte id)
    {
        if (extra != null)
            foreach (var layer in extra.Videos)
                if (layer.Id == id) return layer;
        return null;
    }

    private AudioInput? FindBus(byte id)
    {
        if (extra != null)
            foreach (var bus in extra.Audio)
                if (bus.Id == id && bus.Channel < 0) return bus;
        return null;
    }

    public bool AcceptsVideoTrack(byte trackId) =>
        FindVideo(trackId) is { Buffer: null } && meters![true, trackId].Failure == null;
    public bool AcceptsAudioTrack(byte trackId) =>
        FindBus(trackId) != null && meters![false, trackId].Failure == null;

    public void OnVideoTrack(byte trackId, TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height)
    {
        if (disposed || session is { IsConnected: false } || TransportCompletion.IsCompleted) return;
        CheckActive();
        if (FindVideo(trackId) is not { Buffer: null } layer || width != layer.Width || height != layer.Height ||
            nv12.Length != checked(width * height * 3 / 2))
            throw new ArgumentException("Expected a declared independent NV12 track with matching dimensions.");
        try { EncodePicture(trackId, layer.Encoder, nv12, null, presentationTime.Ticks); }
        catch { failed = true; throw; }
    }

    public void OnAudioTrack(byte trackId, TimeSpan presentationTime, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (disposed || session is { IsConnected: false } || TransportCompletion.IsCompleted) return;
        CheckActive();
        if (FindBus(trackId) is not { } bus || format.SampleRate != pcm.SampleRate ||
            format.Channels != 2 || (samples.Length & 1) != 0)
            throw new ArgumentException("Expected a declared stereo bus at the mixer sample rate.");
        if (!samples.IsEmpty) FeedAudio(bus, presentationTime, samples);
    }

    public StreamTrackStatistics[] GetTrackStatistics(bool resetInterval = false) =>
        meters?.Snapshot(resetInterval) ?? [];

    private IVideoEncoder ActiveVideo(byte id)
    {
        CheckActive();
        if (id == 0 && video != null) return video;
        if (FindVideo(id) is not { } layer) throw new ArgumentOutOfRangeException(nameof(id));
        if (meters![true, id].Failure != null) throw new InvalidOperationException("Video track is disabled.");
        return layer.Encoder;
    }

    public void RequestKeyFrame(byte trackId) => ActiveVideo(trackId).RequestKeyFrame();

    public int SetTargetBitrate(byte trackId, int bitrate)
    {
        if (trackId == 0) return SetTargetBitrate(bitrate);
        int applied = ActiveVideo(trackId).SetTargetBitrate(bitrate);
        meters![true, trackId].Target = applied;
        return applied;
    }

    // Never isolate a transport error, primary encoder error, or cancellation.
    private bool CanIsolate(Exception error) =>
        extra?.Isolate == true && !cancellation.IsCancellationRequested &&
        error is NotSupportedException or InvalidOperationException or IOException or InvalidDataException or TimeoutException or
            ArgumentException or ExternalException or EntryPointNotFoundException;

    private bool Disable(Exception error, bool isVideo, byte id, bool droppedInput = true)
    {
        if (id == 0 || !CanIsolate(error)) return false;
        var meter = meters![isVideo, id];
        meter.Failure = error.GetType().Name;
        // Feedback and drain have no new input. Count a skipped picture at its render call.
        if (droppedInput) meter.Drop();
        return true;
    }

    private void EncodeRenditions(ReadOnlySpan<byte> source, GpuVideoFrame? surface, long ticks)
    {
        int width = mixer.Width, height = mixer.Height;
        var layers = extra!.Videos;
        int end = layers.Count;
        while (end > 0 && layers[end - 1].Buffer == null) end--;
        while (end > 0 && meters![true, layers[end - 1].Id].Failure != null)
            meters[true, layers[--end].Id].Drop();
        GpuVideoFrame? owned = null;
        try
        {
            for (int i = 0; i < end; i++)
            {
                var layer = layers[i];
                var buffer = layer.Buffer!;
                int w = layer.Width, h = layer.Height;
                var scaled = surface == null ? null : extra.Scaler.TryScale(surface, w, h);
                if (scaled == null && surface != null)
                {
                    extra.Readback ??= new byte[checked(mixer.Width * mixer.Height * 3 / 2)];
                    try
                    {
                        if (!surface.TryCopyTo(extra.Readback.AsSpan(0, surface.ByteCount)))
                            throw new IOException("Unable to read back the source for CPU scaling.");
                    }
                    catch (Exception error) when (CanIsolate(error))
                    {
                        // Only the remaining downscales depend on these pixels.
                        for (int j = i; j < end; j++)
                        {
                            var dependent = meters![true, layers[j].Id];
                            dependent.Failure ??= error.GetType().Name;
                            dependent.Drop();
                        }
                        return;
                    }
                    source = extra.Readback;
                }
                var prior = owned;
                surface = owned = scaled;
                prior?.Dispose();
                if (scaled == null)
                {
                    Downsample(source, buffer, width, w, h, 1);
                    Downsample(source[(width * height)..], buffer.AsSpan(w * h), width, w, h / 2, 2);
                }
                // Disabled intermediate layers still provide pixels to smaller active layers.
                var meter = meters![true, layer.Id];
                if (meter.Failure != null) meter.Drop();
                else
                {
                    bool direct = false;
                    try
                    {
                        direct = scaled != null && layer.Encoder is IGpuVideoEncoder gpu && gpu.CanEncode(scaled);
                        if (scaled != null && !direct && !scaled.TryCopyTo(buffer))
                            throw new IOException("Unable to read back the scaled video.");
                    }
                    catch (Exception error) when (Disable(error, true, layer.Id)) { }
                    if (meter.Failure == null)
                        EncodePicture(layer.Id, layer.Encoder, buffer, direct ? scaled : null, ticks);
                }
                width = w;
                height = h;
                source = buffer;
            }
        }
        finally { owned?.Dispose(); }
    }

    private void EncodePicture(byte id, IVideoEncoder encoder, ReadOnlySpan<byte> pixels, GpuVideoFrame? surface, long ticks)
    {
        var meter = meters?[true, id];
        if (meter?.Failure != null) { meter.Drop(); return; }
        IReadOnlyList<EncodedSample>? packets = null;
        var codec = encoder as VideoCodec;
        long begin = Stopwatch.GetTimestamp();
        try
        {
            if (videoPackets != null && (surface == null ? codec?.BufferedEncoder != null : codec?.BufferedGpuEncoder != null))
            {
                videoPackets.Clear();
                var writer = new EncodedPacketWriter(videoPackets);
                if (surface == null) codec!.BufferedEncoder!.EncodeInto(pixels, ticks, videoDuration, ref writer);
                else codec!.BufferedGpuEncoder!.EncodeGpuInto(surface, ticks, videoDuration, ref writer);
            }
            else packets = surface == null ? encoder.Encode(pixels, ticks, videoDuration) :
                ((IGpuVideoEncoder)encoder).EncodeGpu(surface, ticks, videoDuration);
        }
        catch (Exception error) when (Disable(error, true, id)) { return; }
        meter?.Encoded(begin, surface != null);
        if (packets != null) { SendVideo(packets, cancellation, id); return; }
        for (int i = 0; i < videoPackets!.Count; i++)
        {
            var packet = videoPackets[i];
            SendSample(packet with { TrackId = id, PresentationTime = packet.PresentationTime + videoOffset,
                DecodeTime = inferVideoDecodeTime ? null : packet.DecodeTime + videoOffset }, true, cancellation);
        }
    }

    // 2x2 box filter. UV is interleaved, so average U and V independently.
    private static void Downsample(ReadOnlySpan<byte> source, Span<byte> target, int stride, int width, int rows, int step)
    {
        for (int y = 0; y < rows; y++)
        {
            var top = source.Slice(2 * y * stride, stride);
            var bottom = source.Slice((2 * y + 1) * stride, stride);
            var row = target.Slice(y * width, width);
            for (int x = 0; x < width; x++)
            {
                int i = x * 2 - (x & (step - 1));
                row[x] = (byte)((top[i] + top[i + step] + bottom[i] + bottom[i + step] + 2) >> 2);
            }
        }
    }
}

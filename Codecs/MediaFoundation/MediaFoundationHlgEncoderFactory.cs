using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

/// <summary>HEVC Main10 encoder for limited-range BT.2020 HLG P010 frames on Windows.</summary>
/// <remarks>Register only on an HLG output. Create, use and dispose on one MTA worker.</remarks>
public sealed class MediaFoundationHlgEncoderFactory : IVideoEncoderFactory
{
    private readonly DxgiVideoDevice? device;
    private readonly bool allowHostFallback;
    internal bool RequireHardwareMft { get; init; }

    public MediaFoundationHlgEncoderFactory() { }

    /// <summary>Uses P010 textures on the shared device. Optional host fallback is restricted
    /// to initialization and always keeps the HEVC Main10 HLG format.</summary>
    public MediaFoundationHlgEncoderFactory(DxgiVideoDevice device, bool allowHostFallback = false)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.allowHostFallback = allowHostFallback;
    }

    public string Identifier => "media-foundation-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    // Creation must fail explicitly on unsupported hardware. An SDR factory would
    // interpret this registry's P010 frames as NV12.
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsWindows() && settings.MaxBFrames == 0 && codec == VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsAvailable(codec, settings) || ((settings.Width | settings.Height) & 1) != 0 ||
            settings.H264Profile != null || settings.H264Level != null)
            throw new NotSupportedException("Windows HEVC HLG requires even P010 dimensions and no AVC overrides.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.FrameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Bitrate);
        if (settings.GopSize is 0 or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(settings.GopSize));
        return new MediaFoundationVideoEncoderFactory.Encoder(true, settings, hlg: true, device: device,
            allowSoftwareFallback: allowHostFallback, requireHardwareMft: RequireHardwareMft);
    }
}

// A driver can accept the requested media type yet omit or alter the actual colour
// signalling. Validate all SPSs, including replacements, before publishing a picture.
internal sealed class HevcHlgSamples(Func<byte[]?> readHeader)
{
    private readonly byte[]?[] parameters = new byte[3][];
    private byte[]? cachedHeader;
    private bool started;

    public EncodedSample? Process(EncodedSample sample)
    {
        if (!Inspect(sample.Data, out bool key, out var prefix)) return null;
        return sample with { IsKeyFrame = key, Data = prefix == null ? sample.Data : [.. prefix, .. sample.Data] };
    }

    internal void ProcessLast(EncodedPacketBuffer packets)
    {
        if (Inspect(packets[packets.Count - 1].Data, out bool key, out var prefix))
            packets.CompleteLast(key, prefix);
        else
            packets.DiscardLast();
    }

    private bool Inspect(ReadOnlyMemory<byte> data, out bool key, out byte[]? prefix)
    {
        bool picture = false;
        key = false;
        prefix = null;
        int present = 0;
        bool any = false;
        foreach (var unit in AnnexB.Enumerate(data))
        {
            any = true;
            int type = ReadType(unit.Span);
            if (type is >= 32 and <= 34)
            {
                Remember(unit.Span, type);
                present |= 1 << (type - 32);
            }
            picture |= type <= 31;
            key |= type is >= 16 and <= 21;
        }
        if (!any) throw new InvalidDataException("Expected Annex B HEVC from Media Foundation.");
        if (!picture) return false;
        if (!started)
        {
            if (!key) throw new InvalidDataException("Missing initial HEVC random access picture.");
            // Some MFTs expose parameter sets only in MF_MT_MPEG_SEQUENCE_HEADER.
            if (parameters.Contains(null) && readHeader() is { } header)
            {
                foreach (var unit in AnnexB.Enumerate(header))
                {
                    int type = ReadType(unit.Span);
                    if (type is >= 32 and <= 34 && parameters[type - 32] == null) Remember(unit.Span, type);
                }
            }
            if (parameters.Contains(null))
                throw new NotSupportedException("The HEVC encoder did not provide VPS, SPS and PPS.");
            started = true;
        }
        if (key && present != 7)
            prefix = cachedHeader ??= [.. parameters[0]!, .. parameters[1]!, .. parameters[2]!];
        return true;
    }

    private static int ReadType(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 3 || (nal[0] & 128) != 0 || (nal[1] & 7) == 0)
            throw new InvalidDataException("Invalid HEVC NAL unit.");
        return (nal[0] >> 1) & 63;
    }

    private void Remember(ReadOnlySpan<byte> nal, int type)
    {
        // A repeated, already validated parameter set leaves the cached prefix intact.
        if (parameters[type - 32] is { } previous && previous.AsSpan(4).SequenceEqual(nal)) return;
        byte[] annexB = [0, 0, 0, 1, .. nal];
        if (type == 33) HevcHlgSps.Validate(annexB, requireMain10: true);
        parameters[type - 32] = annexB;
        cachedHeader = null;
    }
}

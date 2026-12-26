using HaishinKit.Interop.Windows;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationVideoCodec : MfCodec, IVideoEncoder
{
    public const int Width = 1280;
    public const int Height = 720;
    public const int FrameRate = 30;
    private const uint Video = 0x73646976; // vids
    private const uint H264 = 0x34363248;
    private const uint Hevc = 0x43564548;
    private const uint HevcLevel31 = 93;
    private const uint P010 = 0x30313050;
    private const uint Nv12 = 0x3231564e;
    private static readonly Guid HevcEncoder = new("f2f84074-8bca-40bd-9159-e880f673dd3b");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Rate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid Aspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid Bitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MeanBitrate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid Level = new("96f66574-11c5-4015-8666-bff516436da7");
    private static readonly Guid Stride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    internal static readonly Guid SequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid BPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private MfVideoInput input;

    internal MediaFoundationVideoCodec(bool hevc, VideoEncoderSettings settings)
        : base(hevc ? HevcEncoder : Mf.VideoEncoder,
            transform => Configure(transform, hevc, hevc ? HevcLevel31 : settings.H264Level,
                settings.Width, settings.Height, settings.FrameRate, settings.Bitrate,
                settings.MaxBFrames, settings.GopSize, settings.H264Profile),
            preserveInputTimeline: settings.MaxBFrames > 0) { }

    public byte[]? ReadSequenceHeader()
    {
        ObjectDisposedException.ThrowIf(Transform == 0, this);
        return ReadSequenceHeader(Transform);
    }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> data, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(data, time, duration, ref writer);
        return writer.Owned;
    }

    internal void EncodeInto(ReadOnlySpan<byte> data, long time, long duration, ref EncodedPacketWriter writer)
    {
        input.EnsureActive(Transform, this);
        Push(data, time, duration, ref writer);
    }

    public IReadOnlyList<EncodedSample> Drain()
    {
        if (!input.BeginDrain(Transform, this)) return [];
        EncodedPacketWriter writer = default;
        ReadPackets(ref writer);
        return writer.Owned;
    }

    int IVideoEncoder.SetTargetBitrate(int bitrate)
    {
        SetTargetBitrate(bitrate);
        return bitrate;
    }

    internal void SetTargetBitrate(int bitrate)
    {
        input.EnsureActive(Transform, this);
        SetTargetBitrate(Transform, bitrate);
    }

    internal static void SetTargetBitrate(nint transform, int bitrate) =>
        Mf.SetCodecUInt32(transform, MeanBitrate, (uint)bitrate);

    private static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    void IVideoEncoder.RequestKeyFrame()
    {
        input.EnsureActive(Transform, this);
        RequestKeyFrame(Transform);
    }

    internal static void RequestKeyFrame(nint transform) => Mf.SetCodecUInt32(transform, ForceKeyFrame, 1);

    internal static byte[]? ReadSequenceHeader(nint transform)
    {
        using ComObject type = Mf.GetOutputType(transform);
        return Mf.ReadBlob(type.Pointer, SequenceHeader);
    }

    internal static void Configure(nint transform, bool hevc = false, uint? level = null,
        int width = Width, int height = Height, int frameRate = FrameRate, int bitrate = 1_800_000, int maxBFrames = 0,
        uint? gopSize = null, int? h264Profile = null, bool hlg = false)
    {
        if (maxBFrames > 0)
            Mf.SetCodecUInt32(transform, BPictureCount, (uint)maxBFrames);
        using ComObject output = Mf.CreateType();
        SetVideoType(output.Pointer, hevc ? Hevc : H264, width, height, frameRate);
        Mf.SetUInt32(output.Pointer, Bitrate, checked((uint)bitrate));
        Mf.SetUInt32(output.Pointer, Profile, hlg ? 2u : hevc ? 1u :
            h264Profile is { } profile ? (uint)profile : maxBFrames > 0 ? 77u : 66u);
        if (hlg) SetHlgColor(output.Pointer);
        if (level is uint videoLevel)
            Mf.SetUInt32(output.Pointer, Level, videoLevel);
        Mf.SetType(transform, output.Pointer, input: false);
        using ComObject input = Mf.CreateType();
        SetVideoType(input.Pointer, hlg ? P010 : Nv12, width, height, frameRate);
        Mf.SetUInt32(input.Pointer, Stride, checked((uint)width * (hlg ? 2u : 1u)));
        if (hlg) SetHlgColor(input.Pointer);
        Mf.SetType(transform, input.Pointer, input: true);
        if (gopSize is uint pictures)
            Mf.SetCodecUInt32(transform, GopSize, pictures);
    }

    private static void SetHlgColor(nint type)
    {
        Mf.SetUInt32(type, new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93"), 16); // MFVideoTransFunc_HLG
        Mf.SetUInt32(type, new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935"), 9);  // MFVideoPrimaries_BT2020
        Mf.SetUInt32(type, new Guid("3e23d450-2c75-4d25-a00e-b91670d12327"), 4);  // MFVideoTransferMatrix_BT2020_10
        Mf.SetUInt32(type, new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11"), 2);  // MFNominalRange_16_235
    }

    internal static void SetVideoType(nint type, uint subtype, int width, int height, int frameRate)
    {
        MfMediaType.SetFormat(type, Video, subtype);
        Mf.SetRatio(type, FrameSize, checked((uint)width), checked((uint)height));
        Mf.SetRatio(type, Rate, checked((uint)frameRate), 1);
        Mf.SetRatio(type, Aspect, 1, 1);
        Mf.SetUInt32(type, Interlace, 2); // Progressive
    }
}

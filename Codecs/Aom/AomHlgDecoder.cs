using HaishinKit.Streaming;
using static HaishinKit.Codecs.Aom.AomDecoderNative;

namespace HaishinKit.Codecs.Aom;

public sealed class AomHlgDecoder : IVideoDecoderFactory
{
    public string Identifier => "aom-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; } = [VideoStreamCodec.Av1];
    public static bool Available { get; } = HasBridge();
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Av1 && Available;

    static bool HasBridge() =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()) &&
        NativeBridgeProbe.Inspect(NativeLibraryNames.Aom, typeof(AomHlgDecoder).Assembly, static bridge =>
            bridge.HasExports(nameof(hkaom_decoder_create), nameof(hkaom_decoder_push),
                nameof(hkaom_decoder_next_hlg_frame), nameof(hkaom_decoder_destroy)));

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        IsAvailable(codec) ? new Decoder(output) : throw new NotSupportedException();

    sealed unsafe class Decoder(VideoDecoderOutput output) : IVideoDecoder
    {
        readonly P010Hlg p010 = new(output);
        nint handle = Open();
        SoftwareDecoderInput input;
        DecodedFrameDuration duration;

        static nint Open()
        {
            var state = hkaom_decoder_create();
            return state != 0 ? state : throw new IOException("Could not initialize AV1 HLG decoding.");
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            input.EnsureActive(this);
            fixed (byte* packet = data)
            {
                if (data.IsEmpty || hkaom_decoder_push(handle, packet, (uint)data.Length) != 0)
                    throw new InvalidDataException("Invalid AV1 access unit.");
            }
            byte** planes = stackalloc byte*[3];
            int* strides = stackalloc int[3];
            // The synchronous output callback can dispose or reset this decoder.
            var current = handle;
            while (handle == current)
            {
                int result = hkaom_decoder_next_hlg_frame(handle, out int width, out int height, planes, strides);
                if (result == 0) return;
                if (result < 0 || width < 1 || height < 1)
                    throw new NotSupportedException("Expected limited-range BT.2020 HLG AV1 Main10 4:2:0.");
                p010.Deliver(p010.Pack420(width, height, planes, strides), presentationTime, duration.Next(presentationTime));
            }
        }

        public void Reset()
        {
            input.EnsureOpen(this);
            var replacement = Open();
            hkaom_decoder_destroy(handle);
            handle = replacement;
            duration = default;
            input = default;
        }

        public void Drain() => input.BeginDrain(this); // Push consumed all displayable frames.
        public void Dispose()
        {
            if (!input.TryDispose()) return;
            hkaom_decoder_destroy(handle);
            handle = 0;
        }
    }
}

using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using static HaishinKit.Codecs.Aom.AomDecoderNative;

namespace HaishinKit.Codecs.Aom;

public sealed class AomHlgDecoder : IVideoDecoderFactory
{
    public string Identifier => "aom-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; } = [VideoStreamCodec.Av1];
    public static bool Available { get; } = HasBridge();
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Av1 && Available;

    static bool HasBridge()
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()) ||
            !NativeLibrary.TryLoad(NativeLibraryNames.Aom, typeof(AomHlgDecoder).Assembly, null, out var library)) return false;
        try
        {
            return NativeLibrary.TryGetExport(library, nameof(hkaom_decoder_create), out _) &&
                NativeLibrary.TryGetExport(library, nameof(hkaom_decoder_push), out _) &&
                NativeLibrary.TryGetExport(library, nameof(hkaom_decoder_next_hlg_frame), out _) &&
                NativeLibrary.TryGetExport(library, nameof(hkaom_decoder_destroy), out _);
        }
        finally { NativeLibrary.Free(library); }
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        IsAvailable(codec) ? new Decoder(output) : throw new NotSupportedException();

    sealed unsafe class Decoder(VideoDecoderOutput output) : IVideoDecoder
    {
        nint handle = Open();
        TimeSpan? previous;

        static nint Open()
        {
            var state = hkaom_decoder_create();
            return state != 0 ? state : throw new IOException("Could not initialize AV1 HLG decoding.");
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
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
                var duration = presentationTime - previous.GetValueOrDefault(presentationTime);
                if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMilliseconds(250))
                    duration = TimeSpan.FromSeconds(1d / 30);
                previous = presentationTime;
                output(Pack(width, height, planes, strides), presentationTime, duration);
            }
        }

        // libaom owns the planar storage until its next call. Copy into a retained P010
        // frame and pad odd picture edges to the mixer's even chroma grid.
        static ScreenFrame Pack(int width, int height, byte** planes, int* strides)
        {
            int w = checked(width + (width & 1)), h = checked(height + (height & 1));
            byte[] pixels = new byte[checked(w * h * 3)];
            var samples = MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
            for (int y = 0; y < h; y++)
            {
                var source = (ushort*)(planes[0] + Math.Min(y, height - 1) * strides[0]);
                var row = samples.Slice(y * w, w);
                for (int x = 0; x < width; x++) row[x] = (ushort)(source[x] << 6);
                if (w != width) row[width] = row[width - 1];
            }
            for (int y = 0; y < h / 2; y++)
            {
                var u = (ushort*)(planes[1] + y * strides[1]);
                var v = (ushort*)(planes[2] + y * strides[2]);
                var row = samples.Slice((h + y) * w, w);
                for (int x = 0; x < w / 2; x++)
                {
                    row[2 * x] = (ushort)(u[x] << 6);
                    row[2 * x + 1] = (ushort)(v[x] << 6);
                }
            }
            return new ScreenFrame(pixels, w, h) { Format = VideoLayerFormat.P010HlgBt2020 };
        }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            var replacement = Open();
            hkaom_decoder_destroy(handle);
            handle = replacement;
            previous = null;
        }

        public void Drain() { } // Each push consumed all displayable frames.
        public void Dispose()
        {
            if (handle != 0) hkaom_decoder_destroy(handle);
            handle = 0;
        }
    }
}

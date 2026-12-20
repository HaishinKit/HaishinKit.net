using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs;

// Optional host-supplied bridge. Keep it separate from the macOS AV1-only hkvideo library.
internal sealed class X265HlgEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "x265-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => codec == VideoStreamCodec.HevcAnnexB;
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsAvailable(codec, settings) || settings.Width is < 64 or > 4096 || settings.Height is < 64 or > 4096 ||
            ((settings.Width | settings.Height) & 1) != 0 || settings.FrameRate is < 1 or > 240 ||
            settings.MaxBFrames != 0 || settings.Bitrate < 1000 || settings.GopSize is 0 or > int.MaxValue ||
            settings.H264Profile != null || settings.H264Level != null)
            throw new NotSupportedException("Unsupported x265 HEVC Main10 HLG settings.");
        var handle = hk_video_hevc_hlg_encoder(settings.Width, settings.Height, settings.FrameRate,
            settings.Bitrate / 1000, (int)(settings.GopSize ?? (uint)settings.FrameRate * 2));
        if (!handle.IsInvalid) return new Encoder(handle, settings.Width * settings.Height * 3);
        handle.Dispose();
        throw new NotSupportedException("HEVC HLG requires a compatible 10-bit x265 encoder.");
    }

    sealed class Encoder(Handle handle, int frameBytes) : IVideoEncoder, IBufferedVideoEncoder
    {
        bool force, drained;
        void Check()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("The x265 encoder has been drained.");
        }
        public byte[]? ReadSequenceHeader() { Check(); return null; }
        public void RequestKeyFrame() { Check(); force = true; }
        public int SetTargetBitrate(int bitrate)
        {
            Check();
            ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 1000);
            if (hk_video_bitrate(handle, bitrate / 1000) != 0) throw new InvalidOperationException("x265 bitrate change failed.");
            return bitrate / 1000 * 1000;
        }
        public unsafe IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeInto(frame, time, duration, ref writer);
            return writer.Owned;
        }

        public unsafe void EncodeInto(ReadOnlySpan<byte> frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            Check();
            if (frame.Length != frameBytes) throw new ArgumentException("Expected packed P010.", nameof(frame));
            fixed (byte* input = frame)
            {
                int size = hk_video_encode(handle, input, frameBytes, force ? 1 : 0, out var data, out int key);
                if (size <= 0 || data == null) throw new InvalidDataException("x265 encoding failed.");
                force = false;
                var bytes = new ReadOnlySpan<byte>(data, size);
                if (key != 0) HevcHlgSps.Validate(bytes, requireMain10: true);
                writer.Add(bytes, time, key: key != 0);
                GC.KeepAlive(handle);
            }
        }
        public IReadOnlyList<EncodedSample> Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            drained = true;
            return [];
        }
        public void Dispose() => handle.Dispose();
    }

    sealed class Handle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_video_encoder_close(handle); return true; }
    }
    const string Library = "hkx265";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern Handle hk_video_hevc_hlg_encoder(int w, int h, int fps, int kbps, int gop);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern void hk_video_encoder_close(nint handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int hk_video_bitrate(Handle handle, int kbps);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern unsafe int hk_video_encode(Handle handle, byte* src, int length,
        int force, out byte* data, out int key);
}

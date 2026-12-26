#if !WINDOWS
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Aom;

internal sealed unsafe partial class LinuxVideo : IVideoEncoderFactory
{
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        Supports(codec) && HasExport(nameof(hk_video_encoder));
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => new Encoder(codec, settings);

    internal sealed class Encoder : IVideoEncoder, IBufferedVideoEncoder, IEncoderTargetBitrate
    {
        private readonly EncoderHandle handle;
        private readonly int bytes;
        private bool drained, key;

        public Encoder(VideoStreamCodec codec, VideoEncoderSettings settings)
        {
            if (codec != VideoStreamCodec.Av1 || settings.MaxBFrames != 0)
                throw new NotSupportedException("The libaom SDR encoder supports only AV1 without B-frames.");
            if (settings.Width is < 64 or > 4096 || settings.Height is < 64 or > 4096 ||
                settings.FrameRate is < 1 or > 240 || settings.Bitrate < 1000 || settings.GopSize is 0 or > int.MaxValue ||
                settings.H264Level != null || settings.H264Profile != null)
                throw new NotSupportedException("Expected 64–4096 even dimensions, 1–240 fps and at least 1 kbps.");
            bytes = Nv12Size.ByteCount(settings.Width, settings.Height);
            int gop = (int)(settings.GopSize ?? (uint)(settings.FrameRate * 2));
            int kilobits = settings.Bitrate / 1000;
            handle = hk_video_encoder(1, settings.Width, settings.Height, settings.FrameRate, kilobits, gop);
            if (handle.IsInvalid) throw new InvalidOperationException("Unable to start the AV1 encoder.");
            TargetBitrate = kilobits * 1000;
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("The encoder has been drained.");
        }

        public byte[]? ReadSequenceHeader() { EnsureActive(); return null; } // In-band headers.
        public void RequestKeyFrame() { EnsureActive(); key = true; }
        public int TargetBitrate { get; private set; }

        public int SetTargetBitrate(int bitrate)
        {
            EnsureActive();
            ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 1000);
            int kilobits = bitrate / 1000;
            if (hk_video_bitrate(handle, kilobits) != 0) throw new InvalidOperationException("Bitrate change failed.");
            return TargetBitrate = kilobits * 1000;
        }

        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeInto(nv12, time, duration, ref writer);
            return writer.Owned;
        }

        public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
        {
            EnsureActive();
            if (nv12.Length != bytes) throw new ArgumentException("Expected a packed NV12 frame.", nameof(nv12));
            fixed (byte* input = nv12)
            {
                int size = hk_video_encode(handle, input, bytes, key ? 1 : 0, out byte* data, out int idr);
                if (size <= 0 || data == null) throw new InvalidDataException("Video encoding failed.");
                key = false;
                var packet = new ReadOnlySpan<byte>(data, size);
                writer.Add(packet, time, key: idr != 0);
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

    private sealed class EncoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_video_encoder_close(handle); return true; }
    }

    [DllImport(Library)] private static extern EncoderHandle hk_video_encoder(int av1, int w, int h, int fps, int kbps, int gop);
    [DllImport(Library)] private static extern void hk_video_encoder_close(nint handle);
    [DllImport(Library)] private static extern int hk_video_bitrate(EncoderHandle handle, int kbps);
    [DllImport(Library)] private static extern int hk_video_encode(EncoderHandle handle, byte* src, int length,
        int force, out byte* data, out int key);
}
#endif

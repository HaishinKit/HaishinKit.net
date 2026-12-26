using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.VideoToolbox;

/// <summary>H.264 SDR file decoder with bounded BGRA output and conservative picture reordering.</summary>
/// <remarks>Unlike the low-latency live decoder, this factory retains a conservative DPB window
/// so interleaved file demuxers can decode audio ahead of video presentation. Maximum frame size
/// is 4096 by 4096; the native output queue is limited to 32 frames and 256 MiB.
/// Output duration is zero; the file owner schedules presentation from its demuxed timeline.</remarks>
public sealed class VideoToolboxFileDecoderFactory : IVideoDecoderFactory
{
    const string Library = "hkvtfile";
    public string Identifier => "video-toolbox-file";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) =>
        OperatingSystem.IsMacOS() && codec == VideoStreamCodec.H264AnnexB &&
        NativeBridgeProbe.Inspect(Library, typeof(VideoToolboxFileDecoderFactory).Assembly, static bridge =>
            bridge.HasExports("hk_vt_file_create", "hk_vt_file_free", "hk_vt_file_reset", "hk_vt_file_push",
                "hk_vt_file_drain", "hk_vt_file_read"));
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!IsAvailable(codec)) throw new NotSupportedException("H.264 file playback requires macOS and libhkvtfile.dylib.");
        return new Decoder(output);
    }
    sealed class Decoder(VideoDecoderOutput output) : IVideoDecoder
    {
        readonly DecoderHandle handle = Open();
        byte[] pixels = [];
        bool drained;
        long generation;
        static DecoderHandle Open()
        {
            var handle = new DecoderHandle(CreateNative());
            if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException("Unable to create the VideoToolbox file decoder."); }
            return handle;
        }
        public unsafe void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("Reset the drained file decoder before providing input.");
            if (data.IsEmpty) throw new ArgumentException("Expected one Annex B access unit.", nameof(data));
            // The bridge copies parameter sets and sample bytes before returning. Unpin before callbacks.
            int status;
            fixed (byte* input = data)
                status = PushNative(handle, input, data.Length, pts.Ticks, (dts ?? pts).Ticks);
            Check(status);
            Read();
        }
        void Read()
        {
            long current = generation;
            // A synchronous callback may reset or dispose this decoder.
            while (!handle.IsClosed && current == generation)
            {
                int size = ReadNative(handle, pixels, pixels.Length, out int w, out int h, out long pts);
                if (size == 0) return;
                if (size < 0 || w is <= 0 or > 4096 || h is <= 0 or > 4096 || size != w*h*4)
                    throw new InvalidDataException("Invalid VideoToolbox file frame.");
                if (pixels.Length < size) { pixels = new byte[size]; continue; }
                output(ScreenFrame.FromBgra32(pixels, w, h, w*4), TimeSpan.FromTicks(pts), TimeSpan.Zero);
            }
        }
        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            Check(ResetNative(handle)); generation++; drained = false;
        }
        public void Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) return;
            drained = true;
            Check(DrainNative(handle));
            Read();
        }
        public void Dispose() { generation++; handle.Dispose(); }
    }
    sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DecoderHandle(nint value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() { FreeNative(handle); return true; }
    }
    static void Check(int status)
    {
        if (status != 0) throw new InvalidDataException("VideoToolbox file decoding failed.");
    }
    [DllImport(Library, EntryPoint="hk_vt_file_create")] static extern nint CreateNative();
    [DllImport(Library, EntryPoint="hk_vt_file_free")] static extern void FreeNative(nint handle);
    [DllImport(Library, EntryPoint="hk_vt_file_reset")] static extern int ResetNative(DecoderHandle handle);
    [DllImport(Library, EntryPoint="hk_vt_file_push")] static extern unsafe int PushNative(DecoderHandle handle, byte* data, int size, long pts, long dts);
    [DllImport(Library, EntryPoint="hk_vt_file_drain")] static extern int DrainNative(DecoderHandle handle);
    [DllImport(Library, EntryPoint="hk_vt_file_read")] static extern int ReadNative(DecoderHandle handle, [Out] byte[] data, int capacity, out int w, out int h, out long pts);
}

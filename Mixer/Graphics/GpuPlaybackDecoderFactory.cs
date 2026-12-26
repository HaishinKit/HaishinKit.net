using System.Buffers;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Opt-in bridge from native SDR decoders to StreamSession or file playback.
/// Recent frames can be retained by the compositor. Older ScreenFrames remain readable.</summary>
/// <remarks>For macOS AV1, registration preserves the default libaom startup fallback.
/// Use CodecCapabilities.CreateHardwareDecoderRegistry for an explicit hardware selection.</remarks>
public sealed class GpuPlaybackDecoderFactory : IVideoDecoderFactory
{
    /// <summary>Default packed byte budget per native SDR playback decoder (144 MiB).</summary>
    public static int DefaultMaximumRetainedBytes => 144 * 1024 * 1024;
    // Eleven packed UHD P010 frames cover the same 340 ms at 30 fps as NV12.
    /// <summary>Default packed byte budget per native HLG playback decoder (264 MiB).</summary>
    public static int DefaultHlgMaximumRetainedBytes => 264 * 1024 * 1024;
    internal const int MaximumPictures = 20; // 300 ms at 60 fps plus two presentation slots.
    private readonly VideoStreamCodec codec;
    internal bool RequireHardware { get; init; }
#if WINDOWS
    private readonly DxgiVideoDevice? device;
    public GpuPlaybackDecoderFactory(VideoStreamCodec codec, DxgiVideoDevice device) : this(codec) =>
        this.device = device ?? throw new ArgumentNullException(nameof(device));
#else
    internal IProgress<VideoCodecSelection>? Av1SelectionProgress { get; init; }
#endif

    public GpuPlaybackDecoderFactory(VideoStreamCodec codec)
    {
        this.codec = codec;
        if (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB) return;
#if WINDOWS
        if (codec == VideoStreamCodec.Av1) return;
#else
        if (codec == VideoStreamCodec.Av1 && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())) return;
#endif
        throw new NotSupportedException("GPU playback requires H.264, HEVC or AV1 on a supported platform.");
    }

    /// <summary>Packed byte budget per decoder. Always keeps at least the newest frame.
    /// The default covers twelve UHD NV12 pictures. Set before creating the decoder.</summary>
    public int MaximumRetainedBytes
    {
        get;
        init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    } = DefaultMaximumRetainedBytes;

    /// <summary>Only for sessions whose sole video consumer is VideoPreviewOutput.
    /// Early eviction can keep a CPU snapshot for pictures still awaiting presentation.
    /// Do not access ScreenFrame pixels directly or attach other video consumers.</summary>
    public bool PreviewOnly { get; init; }

    public string Identifier => "gpu-playback";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [codec];
    /// <summary>Checks registration eligibility. H.264 and HEVC checks on macOS and Linux
    /// leave device selection open. Initialization and stream-specific checks can still fail.</summary>
    public bool IsAvailable(VideoStreamCodec candidate)
    {
        if (candidate != codec) return false;
#if WINDOWS
        // Registration participates in Enhanced RTMP codec negotiation. A D3D11
        // device does not imply the optional HEVC transform is installed.
        if (codec == VideoStreamCodec.Av1)
            return OperatingSystem.IsWindows() &&
                HaishinKit.Codecs.MediaFoundation.MediaFoundationDxgiDecoder.IsAv1Supported(device);
        if (codec == VideoStreamCodec.HevcAnnexB)
            return OperatingSystem.IsWindows() && HaishinKit.Interop.MediaFoundation.Mf.HasHevcDecoder();
        return OperatingSystem.IsWindows();
#else
        if (codec == VideoStreamCodec.Av1)
            return OperatingSystem.IsMacOS()
                ? AppleVideoFrame.IsSupported && HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported
                : new HaishinKit.Codecs.Linux.VaapiVideoDecoderFactory().IsAvailable(codec);
        try
        {
            if (OperatingSystem.IsMacOS())
                return HaishinKit.Codecs.VideoToolbox.VideoToolboxDecoderFactory.IsHardwarePlaybackAvailable(codec, surfaces: true);
            return OperatingSystem.IsLinux() && HaishinKit.Codecs.Linux.VaapiVideoDecoderFactory.IsPlaybackAvailable(codec);
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error)) { return false; }
#endif
    }

    public IVideoDecoder Create(VideoStreamCodec candidate, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (candidate != codec) throw new NotSupportedException();
        return CreatePlayback(output, Open, MaximumRetainedBytes, PreviewOnly);
    }

    internal static IVideoDecoder CreatePlayback(VideoDecoderOutput output,
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder Decoder, int Capacity)> open,
        int maximumRetainedBytes, bool previewOnly = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRetainedBytes);
        return new Decoder(output, open, maximumRetainedBytes, previewOnly);
    }

    (IVideoDecoder, int) Open(GpuVideoDecoderOutput output, VideoDecoderOutput host)
    {
#if WINDOWS
        return (HaishinKit.Codecs.MediaFoundation.MediaFoundationDxgiDecoder.CreatePlayback(device, codec, output, host, RequireHardware), MaximumPictures);
#else
        if (OperatingSystem.IsMacOS())
        {
            if (codec == VideoStreamCodec.Av1 && !RequireHardware && AppleVideoFrame.IsSupported)
                return (new HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder(host, hlg: false,
                    requireHardware: false, gpuOutput: output) { SelectionProgress = Av1SelectionProgress }, MaximumPictures);
            return (HaishinKit.Codecs.VideoToolbox.VideoToolboxDecoderFactory.CreateGpu(codec, output, fallback: host), MaximumPictures);
        }
        if (OperatingSystem.IsLinux())
            return new HaishinKit.Codecs.Linux.VaapiVideoDecoderFactory().CreatePlayback(codec, output, host);
        return (VideoCodec.CreateGpuDecoder(codec, output), MaximumPictures);
#endif
    }

    /// <summary>Returns an owned reference when the exact packed image is still on the device.</summary>
    public static GpuVideoFrame? Retain(VideoLayer layer)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, Image>(layer.Pixels, out var image, out int offset, out int length) ||
            offset != 0 || length != layer.Pixels.Length) return null;
        return image.Retain(layer);
    }

    /// <summary>True for a native, borrowed preview layer that can feed the platform compositor.</summary>
    public static bool HasNativePreview(VideoLayer layer) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(layer.Pixels, out var image, out int offset, out _) &&
            offset == 0 && image.Borrowed && image.HasNativePreview(layer);

    /// <summary>Whether a layer still has a buffer on its Vulkan decoder device.
    /// Pass the original layer to VideoCompositor for same-device compute.</summary>
    public static bool HasVulkanBuffer(VideoLayer layer) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(layer.Pixels, out var image, out int offset, out _) &&
            offset == 0 && image.HasVulkanBuffer(layer);

    // Do not touch Pixels.Span to identify a managed playback image.
    internal static void CountReupload(ReadOnlyMemory<byte> pixels)
    {
        if (MemoryMarshal.TryGetMemoryManager<byte, Image>(pixels, out var image) && image.ReadbackSucceeded)
            Interlocked.Increment(ref GpuVideoCounters.PlaybackReuploads);
    }

    internal static bool IsExpiredPreview(ReadOnlyMemory<byte> pixels) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(pixels, out var image) && image.IsExpired;

    // Each decoded GPU picture has its own memory manager, even after eviction.
    // Inspecting the manager must not trigger a readback.
    internal static bool IsPlaybackImage(ReadOnlyMemory<byte> pixels) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(pixels, out var image, out int offset, out int length) &&
        offset == 0 && length == image.Size;

    internal static GpuVideoFrame? RetainVulkan(VideoLayer layer) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(layer.Pixels, out var image, out int offset, out _) &&
            offset == 0 ? image.Retain(layer, vulkanOnly: true) : null;

    /// <summary>Copies a packed layer into caller-owned storage without exposing the
    /// decoder's private readback buffer. The copy is valid after the frame is released.</summary>
    public static void CopyPixels(VideoLayer layer, Span<byte> destination)
    {
        if (layer.Pixels.Length > destination.Length)
            throw new ArgumentException("The destination is too short.", nameof(destination));
        using var borrowed = BorrowPixels(layer.Pixels);
        borrowed.Span.CopyTo(destination);
    }

    // An unexposed playback image cannot alias caller-owned output. Avoid
    // materializing it merely to validate a GPU composition destination.
    internal static bool Overlaps(ReadOnlyMemory<byte> pixels, Span<byte> destination) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(pixels, out var image)
            ? image.Overlaps(destination) : pixels.Span.Overlaps(destination);

    // Private, synchronous access only. Each parallel reader keeps the original
    // manager alive through its last use. Never let the span escape this scope.
    internal static BorrowedPixels BorrowPixels(ReadOnlyMemory<byte> pixels) => new(pixels);

    internal readonly ref struct BorrowedPixels
    {
        readonly Image? owner;
        internal ReadOnlySpan<byte> Span { get; }

        internal BorrowedPixels(ReadOnlyMemory<byte> pixels)
        {
            Span = MemoryMarshal.TryGetMemoryManager<byte, Image>(pixels, out owner, out int offset, out int length)
                ? owner.Borrow().Slice(offset, length) : pixels.Span;
        }

        public void Dispose() => GC.KeepAlive(owner);
    }

    // Resolve the memory manager once per layer and fetch pixels only for visible
    // samples. Hold the descriptor until all synchronous readers finish.
    internal readonly struct LayerSource
    {
        internal readonly VideoLayer Layer;
        readonly Image? owner;
        readonly int offset;

        internal LayerSource(VideoLayer layer)
        {
            Layer = layer;
            MemoryMarshal.TryGetMemoryManager<byte, Image>(layer.Pixels, out owner, out offset, out _);
        }

        internal ReadOnlySpan<byte> Span => owner == null
            ? Layer.Pixels.Span : owner.Borrow().Slice(offset, Layer.Pixels.Length);
    }

    internal static bool ReadPixels(GpuVideoFrame source, Span<byte> pixels)
    {
        try
        {
            if (source.TryCopyTo(pixels)) return true;
        }
        catch (Exception error) when (error is IOException or ExternalException or InvalidOperationException
            or InvalidDataException or ArgumentException or UnauthorizedAccessException or InvalidCastException
            or TimeoutException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Device loss is local to this input. Never expose a partial readback.
        }
        Interlocked.Increment(ref GpuVideoCounters.PlaybackReadbackFailures);
        // Always overwrite a failed or partial readback, including a reused slot.
        int luma = source.Width * source.Height;
        if (source.Format == VideoLayerFormat.P010HlgBt2020)
        {
            var words = MemoryMarshal.Cast<byte, ushort>(pixels);
            words[..luma].Fill(64 << 6);
            words[luma..].Fill(512 << 6);
        }
        else
        {
            pixels[..luma].Fill(16);
            pixels[luma..].Fill(128);
        }
        System.Diagnostics.Trace.TraceWarning("GPU playback readback failed. Substituting black for one frame.");
        return false;
    }

    // Only the built-in playback queue and synchronous readers can give back a
    // picture explicitly. Public outputs still require the weak owner check.
    internal static bool IsGpuPicture(ScreenFrame frame) =>
        MemoryMarshal.TryGetMemoryManager<byte, Image>(frame.Pixels, out _);

    internal static bool AcquirePicture(ScreenFrame frame)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, Image>(frame.Pixels, out var image)) return false;
        Interlocked.Increment(ref image.Users);
        return true;
    }

    internal static bool ReleasePicture(ScreenFrame frame)
    {
        if (!MemoryMarshal.TryGetMemoryManager<byte, Image>(frame.Pixels, out var image)) return false;
        Interlocked.Decrement(ref image.Users);
        return true;
    }

    sealed class ReadbackPool
    {
        const int MaxBytes = 48 * 1024 * 1024;
        readonly List<(WeakReference<Image> Owner, byte[]? Pixels)> entries = new(20);
        int size;

        internal byte[] Rent(int length)
        {
            lock (entries)
            {
                if (size != length)
                {
                    entries.Clear();
                    size = length;
                }
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry.Pixels == null || (entry.Owner.TryGetTarget(out var owner) && !owner.Retired)) continue;
                    entries[i] = (entry.Owner, null);
                    return entry.Pixels;
                }
            }
            return GC.AllocateUninitializedArray<byte>(length);
        }

        // Only track evicted frames. The live decoder window would occupy the
        // entire cache before a single one of its owners could become unreachable.
        internal void Track(Image owner, byte[] pixels)
        {
            lock (entries)
            {
                if (size != pixels.Length) return;
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    if (entry.Pixels != null) continue;
                    entry.Owner.SetTarget(owner);
                    entries[i] = (entry.Owner, pixels);
                    return;
                }
                if (entries.Count < 20 && entries.Count < MaxBytes / size)
                    entries.Add((new(owner, trackResurrection: true), pixels));
            }
        }

        internal void Detach(byte[] pixels)
        {
            lock (entries)
                for (int i = 0; i < entries.Count; ++i)
                    if (entries[i].Pixels == pixels)
                    {
                        entries[i] = (entries[i].Owner, null);
                        return;
                    }
        }

        internal void Clear() { lock (entries) entries.Clear(); }
    }

    // The caller owns the lease. Releasing an unused, short-lived preview
    // must not perform the compatibility readback required for decoder history.
    internal static IDisposable BorrowFrame(GpuVideoFrame source, ReadOnlyMemory<byte> alpha, out ScreenFrame result)
    {
        var image = new Image(source) { Borrowed = true };
        result = new(image.Pixels, source.Width, source.Height, alpha) { Format = source.Format };
        return image;
    }

    // The ScreenFrame API permits consumers to keep pixels after reset or decoder disposal.
    // Materialize on first host access or eviction, whichever comes first. The callbacks in
    // CreateGpuDecoder can avoid this compatibility readback entirely.
    sealed class Image : MemoryManager<byte>
    {
        readonly object gate = new();
        GpuVideoFrame? frame;
        volatile byte[]? host;
        volatile byte[]? exposed;
        // The initial reference stays outstanding permanently if GetVideo or
        // a custom callback can retain this picture. Span and Pin detach in Read.
        internal int Users = 1;
        internal bool Retired => Volatile.Read(ref Users) == 0;
        internal readonly int Size;
        internal bool Borrowed { get; init; }
        private bool presented;
        internal volatile bool ReadbackSucceeded;
        internal bool IsExpired { get { lock (gate) return Borrowed && host == null && frame == null; } }
        ReadbackPool? pool;
        internal Image(GpuVideoFrame source) : this(source, null) { }
        internal Image(GpuVideoFrame source, ReadbackPool? pool)
        {
            this.pool = pool;
            frame = source.Retain();
            Size = source.ByteCount;
        }

        internal ReadOnlyMemory<byte> Pixels => CreateMemory(Size);
        internal bool HasNativePreview(VideoLayer layer)
        {
            lock (gate)
                return frame != null && frame.Storage != VideoSurfaceStorage.VulkanBuffer && layer.Width == frame.Width &&
                    layer.Height == frame.Height && layer.Format == frame.Format && layer.Pixels.Length == Size;
        }

        internal bool HasVulkanBuffer(VideoLayer layer)
        {
            lock (gate)
                return frame?.Storage == VideoSurfaceStorage.VulkanBuffer && layer.Width == frame.Width &&
                    layer.Height == frame.Height && layer.Format == frame.Format && layer.Pixels.Length == Size;
        }

        internal GpuVideoFrame? Retain(VideoLayer layer, bool vulkanOnly = false)
        {
            lock (gate)
            {
                if (frame == null || (vulkanOnly && frame.Storage != VideoSurfaceStorage.VulkanBuffer) ||
                    layer.Width != frame.Width || layer.Height != frame.Height ||
                    layer.Format != frame.Format || layer.Pixels.Length != Size) return null;
                var result = frame.Retain();
                presented = true;
                return result;
            }
        }

        byte[] Read(bool expose = false)
        {
            if (expose && pool != null)
            {
                // A span or pin can outlive this manager. Transfer the array permanently.
                if (host != null) pool.Detach(host);
                pool = null;
            }
            if (host != null) return host;
            ObjectDisposedException.ThrowIf(frame == null, this);
            var source = frame;
            var pixels = pool?.Rent(Size) ?? GC.AllocateUninitializedArray<byte>(Size);
            bool success = ReadPixels(source, pixels);
            ReadbackSucceeded = success;
            host = pixels;
            if (!success)
            {
                frame = null;
                source.Dispose();
            }
            return host;
        }

        internal bool Overlaps(Span<byte> destination) =>
            exposed != null && exposed.AsSpan().Overlaps(destination);

        // Parallel HLG readers sample per pixel. Once published, the completed
        // readback is immutable while its owner is in use.
        internal ReadOnlySpan<byte> Borrow() => host ?? FirstRead();
        byte[] FirstRead() { lock (gate) return Read(); }

        byte[] Expose()
        {
            // Public spans and pins require permanent detachment even if an
            // internal reader already materialized the readback.
            if (exposed is { } pixels) return pixels;
            lock (gate) return exposed = Read(expose: true);
        }
        public override Span<byte> GetSpan() => Expose();
        public override MemoryHandle Pin(int elementIndex = 0) => Expose().AsMemory(elementIndex).Pin();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => Evict();

        internal void Evict(bool early = false)
        {
            lock (gate)
            {
                if (frame == null) return;
                try
                {
                    if (Retired)
                    {
                        // A synchronous compositor may have read this before eviction.
                        if (host != null) pool?.Track(this, host);
                        return;
                    }
                    if (Borrowed && (!early || presented)) return;
                    var pixels = Read();
                    pool?.Track(this, pixels);
                }
                finally { frame?.Dispose(); frame = null; }
            }
        }
    }

    // A built-in decoder that fills rented host pictures can transfer them through
    // this adapter. A raw callback (or any wrapper around it) can retain its array.
    internal static (Func<int, byte[]> Rent, VideoDecoderOutput Deliver)? BindHost(VideoDecoderOutput? output) =>
        output?.Target is Decoder decoder && output == decoder.DeliverHost
            ? (decoder.RentHost, decoder.DeliverOwnedHost) : null;

    sealed class Decoder : ICancellableVideoDecoder
    {
        // Match playback startup without increasing latency or the PCM/video queues.
        static readonly long Window = (Playback.DecodedMediaPlayback.BufferTime + TimeSpan.FromMilliseconds(40)).Ticks;
        readonly Queue<(Image Image, long Pts)> images = new(MaximumPictures);
        readonly ReadbackPool readbacks = new();
        readonly bool previewOnly;
        readonly int capacity, budget;
        readonly VideoDecoderOutput output;
        readonly AutomaticVideoDecoder.HostOutput playback;
        readonly IVideoDecoder decoder;
        int bytes;
        bool drained;

        internal Decoder(VideoDecoderOutput output,
            Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder Decoder, int Capacity)> open,
            int maximumRetainedBytes, bool previewOnly)
        {
            this.previewOnly = previewOnly;
            this.output = output;
            playback = new(output);
            budget = maximumRetainedBytes;
            (decoder, capacity) = open(Deliver, DeliverHost);
            if (capacity is < 1 or > MaximumPictures)
            {
                decoder.Dispose();
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }
        }

        // Actual presentation times account for variable frame rates. The byte
        // sum includes each frame's original resolution and NV12/P010 format.
        void Trim(long pts, int incoming, TimeSpan duration)
        {
            // Low-rate decoders can release a whole reordered group before the
            // first presentation tick. Allow a dozen frame intervals at 15 fps
            // while preserving the picture count and packed byte limits.
            long window = duration > TimeSpan.FromMilliseconds(40)
                ? Math.Min(TimeSpan.TicksPerSecond, Math.Min(duration.Ticks, TimeSpan.TicksPerSecond) * 12)
                : Window;
            // Allow the managed audio clock to catch up after bursts. The same
            // picture and byte caps apply even when presentation runs late.
            if (previewOnly) window = TimeSpan.TicksPerSecond;
            while (images.TryPeek(out var first) && (images.Count >= capacity || bytes > budget - incoming ||
                (Int128)pts - first.Pts > window))
            {
                // A small surface pool or UHD byte limit can be shorter than the
                // actual A/V startup delay. Keep unseen pictures readable until
                // the preview window expires, including when PCM starts late.
                ReleaseOldest(previewOnly && (Int128)pts - first.Pts < window);
            }
        }

        internal byte[] RentHost(int length) => playback.Rent(length);

        internal void DeliverOwnedHost(ScreenFrame picture, TimeSpan pts, TimeSpan duration)
        {
            Trim(pts.Ticks, 0, duration);
            playback.Deliver(picture, pts, duration);
        }

        internal void DeliverHost(ScreenFrame picture, TimeSpan pts, TimeSpan duration)
        {
            // Even a run of non-exportable pictures must let decoder pool entries expire.
            Trim(pts.Ticks, 0, duration);
            output(picture, pts, duration);
        }

        void Deliver(GpuVideoFrame frame, TimeSpan pts, TimeSpan duration)
        {
            Trim(pts.Ticks, frame.ByteCount, duration);
            var image = new Image(frame, readbacks) { Borrowed = previewOnly };
            images.Enqueue((image, pts.Ticks));
            bytes += image.Size;
            Interlocked.Add(ref GpuVideoCounters.BufferedPlaybackBytes, image.Size);
            playback.Deliver(new ScreenFrame(image.Pixels, frame.Width, frame.Height) { Format = frame.Format }, pts, duration);
        }

        void ReleaseOldest(bool early = false)
        {
            var image = images.Dequeue().Image;
            bytes -= image.Size;
            Interlocked.Add(ref GpuVideoCounters.BufferedPlaybackBytes, -image.Size);
            image.Evict(early);
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            drained = false;
            decoder.Push(data, presentationTime, decodeTime);
        }
        public void Drain() => Drain(default);
        public void Drain(CancellationToken cancellationToken)
        {
            decoder.Drain(cancellationToken);
            // A sequence boundary can retire this decoder while its last
            // pictures are still queued on the session's presentation clock.
            drained = previewOnly && !cancellationToken.IsCancellationRequested;
        }
        public void Reset()
        {
            while (images.Count != 0) ReleaseOldest(drained);
            drained = false;
            decoder.Reset();
        }
        public void Dispose()
        {
            try
            {
                while (images.Count != 0) ReleaseOldest(drained);
            }
            finally
            {
                readbacks.Clear();
                decoder.Dispose();
            }
        }
    }
}

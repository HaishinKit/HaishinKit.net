using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Playback;

namespace HaishinKit.Mixer.Graphics;

/// <summary>A single pending video frame for an asynchronous preview consumer.</summary>
/// <remarks>Register on one mixer or playback session. Unregister before disposal.
/// No audio is consumed. The queue replaces pending pictures without waiting for a
/// consumer. Retaining or releasing images may wait on the shared graphics device.
/// CPU images are copied because callback storage is borrowed. At most one
/// superseded CPU copy is kept for reuse. CPU images transferred without a reader
/// are never overwritten. Repeated playback notifications may share the same read-only copy.</remarks>
public sealed class VideoPreviewOutput : IGpuVideoOutput, IFormattedMediaMixerOutput, IBufferedVideoOutput, IDisposable
{
    // Only a mixer snapshot that has never left the queue can be writable.
    private readonly struct MixerCopy(byte[] pixels, int width, int height)
    {
        public readonly byte[] Pixels = pixels;
        public readonly ScreenFrame Frame = new(pixels, width, height);
        public bool Matches(int length, int width, int height) =>
            Pixels.Length == length && Frame.Width == width && Frame.Height == height;
    }

    private readonly object gate = new();
    // Never keep borrowed storage or an already transferred snapshot alive.
    private readonly WeakReference<ScreenFrame?> bufferedSource = new(null);
    private readonly WeakReference<ScreenFrame?> bufferedCopy = new(null);
    private long version;
    private GpuVideoFrame? gpu;
    private ScreenFrame? sharedPlayback;
    private PlaybackCopy? pendingPlayback, sparePlayback;
    private MixerCopy? pendingMixer, spareMixer;
    private TimeSpan? timestamp;
    private bool consumed, disposed;

    /// <summary>Transfers the newest frame to the caller. Exactly one image is present on success.
    /// Dispose an acquired GPU reference after use. Only mixer frames have a timestamp.</summary>
    public bool TryTake(out GpuVideoFrame? native, out ScreenFrame? packed, out TimeSpan? presentationTime) =>
        Take(null, out native, out packed, out presentationTime);

    /// <summary>Takes a preview for synchronous use. CPU planes are valid until the reader's
    /// next use. Use one reader per consumer. Dispose acquired GPU references as usual.</summary>
    public bool TryTake(PlaybackVideoReader reader, out GpuVideoFrame? native, out ScreenFrame? packed,
        out TimeSpan? presentationTime)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return Take(reader, out native, out packed, out presentationTime);
    }

    private bool Take(PlaybackVideoReader? reader, out GpuVideoFrame? native, out ScreenFrame? packed,
        out TimeSpan? presentationTime)
    {
        lock (gate)
        {
            if (consumed)
            {
                (native, packed, presentationTime) = (null, null, null);
                return false;
            }
            (native, packed, presentationTime) = (gpu, pendingMixer?.Frame ?? pendingPlayback?.Frame ?? sharedPlayback, timestamp);
            if (reader != null && packed != null)
            {
                packed = reader.CopyOutput(packed);
                // Keep both private slots across irregular polling. The next submission
                // writes the spare while this picture can still be requeued by identity.
                if (pendingPlayback != null || pendingMixer != null)
                {
                    consumed = true;
                    return true;
                }
            }
            gpu = null;
            sharedPlayback = null;
            pendingPlayback = null;
            pendingMixer = null;
            timestamp = null;
            return native != null || packed != null;
        }
    }

    private bool Replace(GpuVideoFrame? next, PlaybackCopy? playback, TimeSpan? time,
        ScreenFrame? source = null, long? request = null, MixerCopy? mixer = null)
    {
        GpuVideoFrame? release;
        bool accepted;
        lock (gate)
        {
            // A slow retain or copy must not undo Clear or a newer submission.
            accepted = !disposed && (request == null || request == version);
            if (accepted)
            {
                ++version;
                consumed = false;
                bufferedSource.SetTarget(source);
                bufferedCopy.SetTarget(source == null ? null : playback?.Frame);
                release = gpu;
                if (release != null && (next != null || playback != null || mixer != null))
                    Interlocked.Increment(ref GpuVideoCounters.PreviewReplacements);
                sparePlayback = playback is { } copy && pendingPlayback is { } previous &&
                    previous.Matches(copy.Frame) ? previous : null;
                pendingPlayback = playback;
                sharedPlayback = null;
                spareMixer = mixer is { } incoming && pendingMixer is { } dropped &&
                    dropped.Matches(incoming.Pixels.Length, incoming.Frame.Width, incoming.Frame.Height) ? dropped : null;
                pendingMixer = mixer;
                (gpu, timestamp) = (next, time);
            }
            else release = next;
        }
        // A device may block on another thread, even when we reject a late submission.
        release?.Dispose();
        return accepted;
    }

    public GpuVideoSubmission SubmitGpuVideo(TimeSpan presentationTime, GpuVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        long request;
        lock (gate)
        {
            if (disposed) return GpuVideoSubmission.Skipped;
            request = ++version;
        }
        return Replace(frame.Retain(), null, presentationTime, request: request)
            ? GpuVideoSubmission.Accepted : GpuVideoSubmission.Skipped;
    }

    void IStreamPlaybackOutput.OnVideo(ScreenFrame frame) => SubmitPlayback(frame, buffered: false);

    // Only the session can guarantee that repeated references identify one picture.
    // The reader can reuse the same pixel array for a different ScreenFrame.
    void IBufferedVideoOutput.OnBufferedVideo(ScreenFrame frame) => SubmitPlayback(frame, buffered: frame.Alpha.IsEmpty);

    private void SubmitPlayback(ScreenFrame frame, bool buffered)
    {
        long request;
        PlaybackCopy? spare;
        lock (gate)
        {
            if (disposed) return;
            request = ++version;
            if (buffered && bufferedSource.TryGetTarget(out var source) && ReferenceEquals(source, frame))
            {
                if (gpu != null || pendingPlayback != null || sharedPlayback != null)
                {
                    consumed = false;
                    return;
                }
                // TryTake transferred the GPU lease. A live CPU copy is read-only
                // even if it is queued again and superseded before the next take.
                if (bufferedCopy.TryGetTarget(out sharedPlayback)) return;
            }
            spare = sparePlayback;
            sparePlayback = null;
        }

        var layer = new VideoLayer(frame.Pixels, frame.Width, frame.Height, 0, 0, frame.Width, frame.Height)
            { Format = frame.Format };
        // Do not access Pixels.Span before trying the decoder's retained image.
        var image = frame.Alpha.IsEmpty ? GpuPlaybackDecoderFactory.Retain(layer) : null;
        PlaybackCopy? copy = null;
        if (image == null)
        {
            if (GpuPlaybackDecoderFactory.IsExpiredPreview(frame.Pixels)) return;
            // A private readback can return to the decoder pool after this copy.
            using var pixels = GpuPlaybackDecoderFactory.BorrowPixels(frame.Pixels);
            copy = PlaybackCopy.Copy(frame, pixels.Span, frame.Alpha.Span, spare);
        }
        Replace(image, copy, null, buffered ? frame : null, request);
    }

    void IMediaMixerOutput.OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height)
    {
        long request;
        MixerCopy? spare;
        lock (gate)
        {
            if (disposed) return;
            request = ++version;
            spare = spareMixer;
            spareMixer = null;
        }
        // Keep the pending picture available to TryTake throughout the copy.
        var copy = spare is { } available && available.Matches(pixels.Length, width, height)
            ? available : new MixerCopy(GC.AllocateUninitializedArray<byte>(pixels.Length), width, height);
        pixels.CopyTo(copy.Pixels);
        Replace(null, null, time, request: request, mixer: copy);
    }

    void IFormattedMediaMixerOutput.OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) { }
    void IStreamPlaybackOutput.OnAudio(long firstSample, ScreenAudioFrame frame) { }

    /// <summary>Discard the pending frame and any spare CPU copy on disconnect.
    /// Already acquired images remain valid.</summary>
    public void Clear() => Replace(null, null, null);

    public void Dispose()
    {
        GpuVideoFrame? previous;
        lock (gate)
        {
            disposed = true;
            bufferedSource.SetTarget(null);
            bufferedCopy.SetTarget(null);
            previous = gpu;
            gpu = null;
            sharedPlayback = null;
            pendingPlayback = sparePlayback = null;
            pendingMixer = spareMixer = null;
            timestamp = null;
        }
        previous?.Dispose();
    }
}

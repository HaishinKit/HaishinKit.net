using HaishinKit.Mixer.Audio;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Streaming;
using HaishinKit.Codecs;

namespace HaishinKit.Mixer.Recording;

public enum MediaRecordingContainer
{
    MpegTransportStream,
    FragmentedMp4,
    /// <summary>Non-fragmented H.264/AAC MP4 with a portable muxer.</summary>
    Mp4,
    /// <summary>Windows Media Foundation or macOS AVAssetWriter. Select Mp4 for portable recording.</summary>
    NativeMp4
}

/// <summary>Records copied mixer frames on an independent bounded encoder/file worker.</summary>
/// <remarks>The caller selects destination paths and encoding. This API never chooses user folders or overwrites files.</remarks>
public sealed class QueuedMediaRecording : IAsyncDisposable
{
    readonly object gate = new();
    readonly int width, height;
    readonly MixerAudioFormat format;
    readonly VideoCodecRegistry? videoRegistry;
    readonly AudioCodecRegistry? audioRegistry;
    Task worker = Task.CompletedTask;
    bool disposed;
    sealed record Input(MediaSendQueue Queue, MediaRecordingTracks Tracks);
    MediaSendQueue? pending;
    volatile Input? active;
    volatile int seconds = -1, frameRate = 30;
    Exception? error;
    string? filePath;
    public int FrameRate => frameRate;
    public int Seconds => seconds;
    public string? FilePath => Volatile.Read(ref filePath);
    public Exception? LastError => Volatile.Read(ref error);
    public bool TooShort { get; private set; }
    public bool Running { get { lock (gate) return !worker.IsCompleted; } }
    /// <summary>True once the worker can receive frames. Starting the encoders can take time.</summary>
    public bool AcceptingInput => active != null;
    public Task Completion { get { lock (gate) return worker; } }
    public QueuedMediaRecording(int width, int height, MixerAudioFormat? format = null,
        VideoCodecRegistry? videoRegistry = null, AudioCodecRegistry? audioRegistry = null)
    {
        if (width < 2 || height < 2 || ((width | height) & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        _ = checked(width * height * 3 / 2);
        this.width = width; this.height = height; this.format = format ?? new(48000, 2);
        this.videoRegistry = videoRegistry; this.audioRegistry = audioRegistry;
    }

    public void Video(TimeSpan time, ReadOnlySpan<byte> nv12)
    {
        if (active is { Tracks: not MediaRecordingTracks.Audio } input) input.Queue.Video(time, nv12);
    }

    public void Audio(TimeSpan time, ReadOnlySpan<short> pcm)
    {
        if (active is { Tracks: not MediaRecordingTracks.Video } input) input.Queue.Audio(time, pcm);
    }

    /// <summary>Checks selected tracks, codecs, PCM, geometry and container restrictions without
    /// opening files or encoders. Provider-specific settings and installed libraries still require a probe.</summary>
    public bool SupportsSettings(MediaMixerEncoding encoding, MediaRecordingContainer container,
        MediaRecordingTracks tracks, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        try
        {
            ValidateRequest(encoding, container, tracks);
            ValidateContainer(encoding, container, tracks);
            reason = null;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            reason = error.Message;
            return false;
        }
    }

    static void ValidateRequest(MediaMixerEncoding encoding, MediaRecordingContainer container, MediaRecordingTracks tracks)
    {
        if (!Enum.IsDefined(container)) throw new ArgumentOutOfRangeException(nameof(container));
        if (!Enum.IsDefined(tracks)) throw new ArgumentOutOfRangeException(nameof(tracks));
        if (tracks.HasFlag(MediaRecordingTracks.Video) && encoding.MaxBFrames != 0)
            throw new NotSupportedException("Queued recording requires video without B-frames.");
        // Native writer failures have always been reported asynchronously via LastError.
        if (container != MediaRecordingContainer.NativeMp4 &&
            MediaRecordingCapabilities.GetOptions(container)?.Tracks.Contains(tracks) == false)
            throw new NotSupportedException(container == MediaRecordingContainer.MpegTransportStream
                ? "MPEG-TS requires both tracks." : "This MP4 writer requires video. Use Mp4 to record audio alone.");
    }

    MediaRecordingOptions ValidateContainer(MediaMixerEncoding encoding, MediaRecordingContainer container, MediaRecordingTracks tracks)
    {
        // Native writers may own their encoders and bypass MediaMixerOutput entirely.
        ArgumentNullException.ThrowIfNull(encoding.VideoRenditions);
        ArgumentNullException.ThrowIfNull(encoding.AudioChannelTracks);
        ArgumentNullException.ThrowIfNull(encoding.VideoInputs);
        ArgumentNullException.ThrowIfNull(encoding.AudioMixTracks);
        if (encoding.VideoRenditions.Count != 0 || encoding.AudioChannelTracks.Count != 0 ||
            encoding.VideoInputs.Count != 0 || encoding.AudioMixTracks.Count != 0)
            throw new NotSupportedException("Queued recording accepts only the primary video and audio tracks.");
        var options = MediaRecordingCapabilities.GetOptions(container)
            ?? throw new PlatformNotSupportedException("Native MP4 requires net10.0-windows on Windows or macOS 27.2+.");
        bool video = tracks.HasFlag(MediaRecordingTracks.Video), audio = tracks.HasFlag(MediaRecordingTracks.Audio);
        if ((video && !options.VideoCodecs.Contains(encoding.VideoCodec)) ||
            (audio && !options.AudioCodecs.Contains(encoding.AudioCodec)))
            throw new NotSupportedException(container == MediaRecordingContainer.MpegTransportStream
                ? "MPEG-TS requires H.264 or HEVC with AAC or Opus."
                : "MP4 requires H.264 video and AAC audio for the selected tracks.");
        MediaMixerOutput.ValidateEncoding(encoding, tracks);
        if (options.OwnsEncoders)
        {
            if (!options.Tracks.Contains(tracks) || (audio && (format.SampleRate != 48_000 || format.Channels != 2)) ||
                encoding.H264Profile != null || encoding.H264Level != null || encoding.GopSize != null ||
                encoding.VideoEncoderIdentifier != null || videoRegistry != null || (audio && audioRegistry != null))
                throw new NotSupportedException("AVAssetWriter requires video, optional 48 kHz stereo and its own encoder settings. Use Mp4 for custom settings.");
            MacMp4Recording.ValidateEncoding(width, height, encoding.FrameRate, encoding.VideoBitrate,
                audio ? encoding.AudioBitrate : 128_000);
        }
        if (container is MediaRecordingContainer.Mp4 or MediaRecordingContainer.FragmentedMp4 &&
            ((video && (width > ushort.MaxValue || height > ushort.MaxValue)) || (audio && format.SampleRate > ushort.MaxValue)))
            throw new NotSupportedException("Portable MP4 requires dimensions and sample rates that fit in 16 bits.");
        if (audio && encoding.AudioCodec == AudioStreamCodec.Opus && format.SampleRate != 48_000)
            throw new NotSupportedException("Opus recording requires 48 kHz PCM.");
        // Flat MP4 parses the SDK's indexed ASC. ADTS also accepts index 12 (7350 Hz).
        // Other writers can use a registered encoder's own AudioSpecificConfig.
        if (audio && encoding.AudioCodec == AudioStreamCodec.AacRaw &&
            (container == MediaRecordingContainer.Mp4 ||
             container == MediaRecordingContainer.MpegTransportStream && format.SampleRate != 7350) &&
            !AudioCodec.AacSampleRates.Contains(format.SampleRate))
            throw new NotSupportedException("This container requires a supported indexed AAC-LC sample rate.");
        return options;
    }

    /// <summary>Starts recording. MPEG-TS always retains its audio track.</summary>
    public void Start(string path, MediaMixerEncoding encoding, MediaRecordingContainer container = MediaRecordingContainer.MpegTransportStream,
        bool includeAudio = true) => Start(path, encoding, container, includeAudio || container == MediaRecordingContainer.MpegTransportStream
            ? MediaRecordingTracks.AudioVideo : MediaRecordingTracks.Video);

    /// <summary>Starts a recording and opens encoders only for the selected tracks.</summary>
    public void Start(string path, MediaMixerEncoding encoding, MediaRecordingContainer container, MediaRecordingTracks tracks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path); ArgumentNullException.ThrowIfNull(encoding);
        string destination = Path.GetFullPath(path);
        ValidateRequest(encoding, container, tracks);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!worker.IsCompleted) throw new InvalidOperationException("Recording already in progress.");
            frameRate = encoding.FrameRate; seconds = -1; error = null; filePath = null; TooShort = false;
            // Slow native initialization must not consume the queue's latency budget.
            var queue = pending = new MediaSendQueue(width, height) { ReportAudioTime = tracks == MediaRecordingTracks.Audio };
            worker = Task.Factory.StartNew(() => Write(queue, destination, encoding, container, tracks),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    public Task StopAsync()
    {
        lock (gate) return StopLocked();
    }

    Task StopLocked()
    {
        active = null;
        pending?.Drain();
        pending = null;
        return worker;
    }

    void Write(MediaSendQueue queue, string path, MediaMixerEncoding encoding, MediaRecordingContainer container, MediaRecordingTracks tracks)
    {
        try
        {
            var options = ValidateContainer(encoding, container, tracks);
            bool audio = tracks.HasFlag(MediaRecordingTracks.Audio);
            using var timeout = new CancellationTokenSource();
            IAbortableRecording? mp4;
            if (options.OwnsEncoders)
            {
                using var native = new MacMp4Recording(path, width, height, encoding.FrameRate,
                    encoding.VideoBitrate, audio ? encoding.AudioBitrate : 128_000, audio);
                mp4 = native;
                // AVAssetWriter consumes raw mixer frames and owns both encoders.
                try
                {
                    Send(queue, tracks, native, Task.Delay(Timeout.InfiniteTimeSpan), timeout);
                    if (seconds < 0) mp4.Abort();
                }
                catch { mp4.Abort(); throw; }
            }
            else
            {
                IStreamSession CreateTransport() => container switch
                {
                    MediaRecordingContainer.MpegTransportStream => new TransportStreamRecording(path),
                    MediaRecordingContainer.FragmentedMp4 => new FragmentedMp4Recording(path, audio),
                    MediaRecordingContainer.Mp4 => new Mp4Recording(path, tracks),
#if WINDOWS
                    MediaRecordingContainer.NativeMp4 => new MediaFoundationMp4Recording(path, encoding.AudioBitrate, tracks),
#endif
                    _ => throw new PlatformNotSupportedException("Native MP4 requires Windows or macOS.")
                };
                var mixer = new MediaMixer(width, height, null, format);
                IStreamSession? transport = null;
                using var output = MediaMixerOutput.StartRecording(mixer, () => transport = CreateTransport(),
                    encoding, tracks, timeout.Token, videoRegistry, audioRegistry);
                mp4 = transport as IAbortableRecording;
                if (container == MediaRecordingContainer.MpegTransportStream) Volatile.Write(ref filePath, path);
                Send(queue, tracks, output, output.TransportCompletion, timeout);
            }
            if (mp4?.Saved == true) Volatile.Write(ref filePath, path);
            TooShort = seconds < 0 || FilePath == null || new FileInfo(path).Length == 0;
        }
        catch (Exception failure) { Volatile.Write(ref error, failure); }
        finally { lock (gate) { active = null; pending = null; } queue.Dispose(); }
    }

    void Send(MediaSendQueue queue, MediaRecordingTracks tracks, IFormattedMediaMixerOutput output, Task completion, CancellationTokenSource timeout)
    {
        try
        {
            lock (gate) { if (pending == queue) active = new(queue, tracks); }
            queue.Send(output, completion, format, timeout, TimeSpan.FromSeconds(10), value => seconds = value);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            timeout.Cancel();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task completion;
        lock (gate)
        {
            disposed = true;
            completion = StopLocked();
        }
        await completion.ConfigureAwait(false);
    }
}

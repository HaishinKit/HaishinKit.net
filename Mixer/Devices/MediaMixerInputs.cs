using HaishinKit.Codecs;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Devices;

/// <summary>Registers camera, screen and microphone inputs from <see cref="MediaDevices.ListDevices"/>.</summary>
/// <remarks>Open and replace inputs on the mixer's owner thread. Opening waits up to eight seconds for
/// initial media. Optional factories return a fresh owned device session for each open, including restarts.
/// Statistics count the raw frames and PCM blocks delivered by the session before mixing or resampling.</remarks>
public static class MediaMixerInputs
{
    /// <summary>Attaches the latest camera frame, or detaches the track when camera is null.</summary>
    public static void AttachCamera(this ManagedMediaMixer mixer, int track, MediaDevice? camera,
        ScreenPlacement? placement = null, int zIndex = 0, byte opacity = 255,
        int width = 640, int height = 360, int frameRate = 30,
        Func<Action<ScreenFrame>, MediaDeviceSession>? sessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        if (camera is { Kind: not MediaDeviceKind.Camera })
            throw new ArgumentException("A camera device is required.", nameof(camera));
        if (camera != null && sessionFactory == null)
        {
            Nv12Size.ByteCount(width, height);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        }
        mixer.AttachVideo(track, camera == null ? null : () => OpenVideo(camera,
            sessionFactory ?? (receive => MediaDeviceSession.Camera(receive, width, height, frameRate))),
            placement, zIndex, opacity);
    }

    /// <summary>Attaches a display or window at an even capture size, or detaches the video track when null.</summary>
    /// <remarks>Keep the original device from MediaDevices.ListScreens for window capture.
    /// Open on a worker thread after arranging screen capture permissions.</remarks>
    public static void AttachScreen(this ManagedMediaMixer mixer, int track, MediaDevice? screen,
        ScreenPlacement? placement = null, int zIndex = 0, byte opacity = 255,
        int width = 1280, int height = 720, int frameRate = 30,
        Func<Action<ScreenFrame>, MediaDeviceSession>? sessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        if (screen is { Kind: not MediaDeviceKind.Screen })
            throw new ArgumentException("A screen or window device is required.", nameof(screen));
        if (screen != null && sessionFactory == null)
        {
            MediaDeviceSession.ValidateScreenSize(width, height);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        }
        mixer.AttachVideo(track, screen == null ? null : () => OpenVideo(screen,
            sessionFactory ?? (receive => MediaDeviceSession.Screen(receive, width, height, frameRate))),
            placement, zIndex, opacity);
    }

    /// <summary>Attaches a display or window using the source size rules of
    /// <see cref="MediaDeviceSession.ScreenAtSourceSize(Action{ScreenFrame}, int)"/>, or detaches the video track when null.</summary>
    public static void AttachScreenAtSourceSize(this ManagedMediaMixer mixer, int track, MediaDevice? screen,
        ScreenPlacement? placement = null, int zIndex = 0, byte opacity = 255, int frameRate = 30,
        Func<Action<ScreenFrame>, MediaDeviceSession>? sessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        if (screen != null && sessionFactory == null)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        mixer.AttachScreen(track, screen, placement, zIndex, opacity,
            sessionFactory: sessionFactory ?? (receive => MediaDeviceSession.ScreenAtSourceSize(receive, frameRate)));
    }

    /// <summary>Attaches a live microphone at the configured mixer's rate, or 48 kHz by default.
    /// Passing null detaches the track. The mixer handles mono downmix and gain.</summary>
    public static void AttachMicrophone(this ManagedMediaMixer mixer, int track, MediaDevice? microphone,
        float gain = 1, bool muted = false, Func<Action<short[]>, MediaDeviceSession>? sessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        mixer.AttachMicrophoneAtSampleRate(track, microphone, mixer.Mixer.AudioFormat?.SampleRate ?? 48_000,
            gain, muted, sessionFactory);
    }

    /// <summary>Attaches a microphone at an explicit mixer output rate (indexed AAC rates from 8 to 96 kHz).
    /// For a mixer without a fixed format, pass this same rate on every audio pull.</summary>
    public static void AttachMicrophoneAtSampleRate(this ManagedMediaMixer mixer, int track, MediaDevice? microphone,
        int sampleRate, float gain = 1, bool muted = false, Func<Action<short[]>, MediaDeviceSession>? sessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        if (microphone is { Kind: not MediaDeviceKind.Microphone })
            throw new ArgumentException("A microphone device is required.", nameof(microphone));
        if (microphone != null)
        {
            if (!AudioCodec.AacSampleRates.Contains(sampleRate))
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (mixer.Mixer.AudioFormat is { } format && format.SampleRate != sampleRate)
                throw new ArgumentException("The microphone output rate must match the mixer.", nameof(sampleRate));
        }
        mixer.AttachAudio(track, microphone == null ? null : () => OpenMicrophone(microphone, sampleRate,
            sessionFactory), gain, muted);
    }

    private static (ScreenVideoSource, IDisposable) OpenVideo(MediaDevice device,
        Func<Action<ScreenFrame>, MediaDeviceSession> create)
    {
        ScreenFrame? latest = null;
        var capture = new Capture();
        capture.Start(device, create(frame =>
        {
            Volatile.Write(ref latest, frame);
            capture.Received(true, frame.Pixels.Length);
        }));
        return (_ =>
        {
            capture.CheckHealth();
            return Volatile.Read(ref latest);
        }, capture);
    }

    private static (ScreenAudioSource, IDisposable) OpenMicrophone(MediaDevice device, int sampleRate,
        Func<Action<short[]>, MediaDeviceSession>? create)
    {
        var capture = new MicrophoneCapture(sampleRate);
        void Receive(ReadOnlySpan<short> samples)
        {
            if (samples.Length == 0) return;
            if ((samples.Length & 1) != 0) throw new IOException("Expected complete stereo PCM frames.");
            bool available = capture.Buffer.Append(samples);
            capture.Received(false, checked(samples.Length * sizeof(short)), available);
        }
        capture.Start(device, create == null ? MediaDeviceSession.MixerMicrophone(Receive) : create(samples =>
        {
            ArgumentNullException.ThrowIfNull(samples);
            Receive(samples);
        }));
        return ((_, count) =>
        {
            capture.CheckHealth();
            return capture.Buffer.Read(count);
        }, capture);
    }

    private sealed class MicrophoneCapture(int sampleRate) : Capture, IBufferedAudioInput
    {
        private MicrophoneBuffer buffer = new(sampleRate);
        public MicrophoneBuffer Buffer => Volatile.Read(ref buffer);

        // Swap the FIFO and converter together. An in-flight callback finishes on the old buffer.
        public void DiscardBufferedAudio() => Interlocked.Exchange(ref buffer, new MicrophoneBuffer(sampleRate));
    }

    // Convert on the producer's uninterrupted 48 kHz timeline. A live FIFO cannot serve
    // overlapping resampler windows, and render block sizes need not align with the device.
    private sealed class MicrophoneBuffer(int sampleRate)
    {
        private readonly PcmInputBuffer fifo = new(sampleRate);
        private readonly MixerAudioBlockConverter? converter = sampleRate == 48_000 ? null : new(new(sampleRate, 2));
        private readonly short[] block = sampleRate == 48_000 ? [] : new short[960 * 2];
        private int written;
        private short[] render = [];

        // ManagedMediaMixer requires serialized renders. Each pull finishes mixing before the next.
        // Keep up to 2048 frames per microphone, enough for a 20 ms block at 96 kHz.
        public ScreenAudioFrame Read(int frames)
        {
            int length = checked(frames * 2);
            var samples = render;
            if (samples.Length < length)
            {
                samples = new short[length];
                if (frames <= 2048) render = samples;
            }
            fifo.Read(samples.AsSpan(0, length));
            return new ScreenAudioFrame(samples.AsMemory(0, length), 2);
        }

        public bool Append(ReadOnlySpan<short> pcm)
        {
            bool available = converter == null;
            if (converter == null) fifo.Append(pcm);
            else
            {
                while (!pcm.IsEmpty)
                {
                    int count = Math.Min(block.Length - written, pcm.Length);
                    pcm[..count].CopyTo(block.AsSpan(written));
                    written += count;
                    pcm = pcm[count..];
                    if (written != block.Length) continue;
                    fifo.Append(converter.Convert(block));
                    written = 0;
                    available = true;
                }
            }
            return available;
        }
    }

    private class Capture : IDisposable, IInputCaptureStatisticsSource
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MediaTrafficCounter statistics = new();
        private MediaDeviceSession session = null!;

        public void Start(MediaDevice device, MediaDeviceSession session)
        {
            this.session = session ?? throw new InvalidOperationException("A device session is required.");
            try
            {
                session.SwitchAsync(device).GetAwaiter().GetResult();
                Task.WhenAny(ready.Task, session.Completion).WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                CheckHealth();
            }
            catch (Exception startupFailure)
            {
                ManagedMediaMixer.Rollback(startupFailure, Dispose);
                throw;
            }
        }

        public void Received(bool video, int bytes, bool available = true)
        {
            statistics.Add(video, bytes);
            if (available) ready.TrySetResult();
        }

        public InputCaptureStatistics GetCaptureStatistics(bool resetInterval = false)
        {
            var sample = statistics.Read(resetInterval);
            return new(sample.Total, sample.Interval, sample.IntervalDuration);
        }

        public void CheckHealth()
        {
            if (session.Completion.IsCompleted)
            {
                session.Completion.GetAwaiter().GetResult();
                throw new IOException("The capture device stopped producing media.");
            }
        }

        public void Dispose() => session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

using HaishinKit.Mixer.Devices;

namespace HaishinKit.Mixer.Audio;

/// <summary>One independently gained/muted microphone track, owned by one audio worker.</summary>
public sealed class MicrophoneInputTrack : IDisposable
{
    public MediaDevice Device { get; }
    readonly bool captureDevice;
    readonly Func<Action<short[]>, MediaDeviceSession>? createSession;
    /// <summary>Creates a lazy microphone device track, or a track owning a caller-fed buffer.</summary>
    public MicrophoneInputTrack(MediaDevice device, PcmInputBuffer? input = null)
        : this(device, input, null) { }

    internal MicrophoneInputTrack(MediaDevice device, PcmInputBuffer? input,
        Func<Action<short[]>, MediaDeviceSession>? sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Kind != MediaDeviceKind.Microphone) throw new ArgumentException("Expected a microphone device.", nameof(device));
        Device = device;
        captureDevice = input == null;
        createSession = captureDevice ? sessionFactory : null;
        buffer = input ?? new();
    }
    public volatile int Gain = 100;
    public volatile bool Muted;
    /// <summary>A read failed. Clear this flag before the next read to retry.</summary>
    public volatile bool Failed;
    readonly PcmInputBuffer buffer;
    volatile MediaDeviceSession? session;
    volatile Exception? lastError;

    /// <summary>The current capture worker's exception, or the error retained by a failed read until retry.</summary>
    /// <remarks>Safe to inspect from another thread. A capture fault can appear before the next
    /// <see cref="Read"/> sets <see cref="Failed"/>. Muting and FIFO underflow are normal.</remarks>
    public Exception? LastError => session?.Completion.Exception?.InnerException ?? lastError;

    public bool Read(Span<short> samples, bool muted)
    {
        if (Failed) return false;
        if (lastError != null) lastError = null;
        buffer.Muted = muted || Muted;
        try
        {
            if (captureDevice && session == null)
            {
                session = createSession == null
                    ? MediaDeviceSession.MixerMicrophone(buffer.Append)
                    : createSession(buffer.Append);
                session.SwitchAsync(Device).GetAwaiter().GetResult();
            }
            if (session?.Completion is { IsCompleted: true } completed)
            {
                completed.GetAwaiter().GetResult();
                throw new IOException("The microphone stopped producing audio.");
            }
            buffer.Read(samples);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lastError = ex;
            // A secondary cancellation failure must not replace the failed read.
            try { Stop(); }
            catch (AggregateException) { }
            Failed = true;
            return false;
        }
    }

    public void Dispose() => Stop();

    /// <summary>Releases capture and discards queued samples. A failed read stays latched until retry.</summary>
    public void Stop()
    {
        try { session?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        finally
        {
            // The session joins its worker even when a cancellation callback fails.
            session = null;
            buffer.Clear();
        }
    }
}


using HaishinKit.Mixer.Devices;

namespace HaishinKit.Mixer.Audio;

/// <summary>One independently gained/muted microphone track, owned by one audio worker.</summary>
public sealed class MicrophoneInputTrack : IDisposable
{
    public MediaDevice Device { get; }
    readonly bool external;
    /// <summary>Creates a lazy microphone device track, or a track owning a caller-fed buffer.</summary>
    public MicrophoneInputTrack(MediaDevice device, PcmInputBuffer? input = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Kind != MediaDeviceKind.Microphone) throw new ArgumentException("Expected a microphone device.", nameof(device));
        Device = device; external = input != null; buffer = input ?? new();
    }
    public volatile int Gain = 100;
    public volatile bool Muted;
    public volatile bool Failed;
    readonly PcmInputBuffer buffer;
    MediaDeviceSession? session;

    public bool Read(Span<short> samples, bool muted)
    {
        if (Failed) return false;
        buffer.Muted = muted || Muted;
        try
        {
            if (!external && session == null)
            {
                session = MediaDeviceSession.Microphone(buffer.Append);
                session.SwitchAsync(Device).GetAwaiter().GetResult();
            }
            if (session?.Completion.IsFaulted == true) session.Completion.GetAwaiter().GetResult();
            buffer.Read(samples);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Stop();
            Failed = true;
            return false;
        }
    }

    public void Dispose() => Stop();

    public void Stop()
    {
        session?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        session = null;
        buffer.Clear();
    }
}


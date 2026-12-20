using HaishinKit.Streaming.Rtmp;

namespace HaishinKit.Mixer;

public static class RtmpMixerExtensions
{
    /// <summary>Uses this mixer as the source for the stream's next name-only PublishAsync call.</summary>
    /// <param name="mixer">The caller-owned mixer.</param>
    /// <param name="stream">An idle, caller-owned RTMP stream. A stream can have one mixer source.</param>
    /// <remarks>Binding alone does not start encoding. Continue rendering timed NV12 and PCM blocks.
    /// The binding persists across stream closes. Disposing the stream releases the binding.</remarks>
    /// <exception cref="InvalidOperationException">The stream is busy or bound to another mixer.</exception>
    public static void AddOutput(this MediaMixer mixer, RtmpStream stream)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        ArgumentNullException.ThrowIfNull(stream);
        stream.Attach(mixer);
    }

    /// <summary>Removes this mixer's binding after the stream has stopped.</summary>
    /// <param name="mixer">The caller-owned mixer.</param>
    /// <param name="stream">The stream to unbind. Other streams and the connection remain active.</param>
    /// <exception cref="InvalidOperationException">The bound stream has not finished closing.</exception>
    public static void RemoveOutput(this MediaMixer mixer, RtmpStream stream)
    {
        ArgumentNullException.ThrowIfNull(mixer);
        ArgumentNullException.ThrowIfNull(stream);
        stream.Detach(mixer);
    }
}

namespace HaishinKit.Streaming;

/// <summary>Observes decoder output before the playback clock schedules delivery.</summary>
/// <remarks>Callbacks are synchronous on a decoding worker. Keep them short and do not
/// synchronously wait for playback to close. An in-flight callback may complete after detaching.</remarks>
public interface IStreamPlaybackObserver
{
    /// <summary>Signals a new RTMP or SRT input stream before its media callbacks. An external decoder may start before media arrives.</summary>
    void OnInputStreamStarted() { }

    /// <summary>Reports the decoded video presentation timestamp before local playback alignment.</summary>
    void OnVideoFrame(TimeSpan presentationTime);

    /// <summary>Reports PCM directly from the in-process decoder before playback conversion, trimming or gain.</summary>
    /// <remarks>The supplied format describes the decoder PCM, which can differ from playback PCM.
    /// Copy samples synchronously if needed later. External decoders that produce only converted PCM do not report this callback.</remarks>
    void OnDecoderAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, PlaybackPcmFormat format) { }

    /// <summary>Reports decoded interleaved PCM16. Copy the samples before returning to retain them.</summary>
    void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels);

    /// <summary>Reports the format of the PCM delivered to the observer. The default forwards to the existing callback.</summary>
    void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, PlaybackPcmFormat format) =>
        OnAudioBuffer(presentationTime, samples, format.SampleRate, format.Channels);
}

/// <summary>Format of the interleaved PCM delivered by the playback pipeline.</summary>
public readonly record struct PlaybackPcmFormat(int SampleRate, int Channels)
{
    /// <summary>Number of bits in each signed PCM sample.</summary>
    public int BitsPerSample => 16;
}

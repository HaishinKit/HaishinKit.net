namespace HaishinKit.Playback;

// Playback decoders own their native codec and 48 kHz stereo conversion.
// ADTS provides exact durations in ticks. Raw AAC callers provide only a PTS.
internal interface IAacPlayback : IDisposable
{
    int SampleRate { get; }
    void Configure(ReadOnlySpan<byte> asc);
    void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts, long? duration = null);
    // Discard decoder and resampler history. The session and queued PCM survive.
    void EndSequence();

    static IAacPlayback Create(IDecodedAudioSink playback, bool initializeRuntime = true)
    {
#if WINDOWS
        return new Codecs.MediaFoundation.MediaFoundationAudioDecoder(playback, initializeRuntime);
#else
        return new AacPlayback(playback);
#endif
    }
}

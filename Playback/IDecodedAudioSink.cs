namespace HaishinKit.Playback;

// Shared destination for the live playback scheduler and independently scheduled file layers.
internal interface IDecodedAudioSink
{
    void ObserveDecoderAudio(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels);
    void AddAudio(TimeSpan time, short[] pcm);
}

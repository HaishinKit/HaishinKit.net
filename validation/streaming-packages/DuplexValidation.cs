#if TEST_WebRtc
using HaishinKit.Codecs;
using HaishinKit.Streaming;
using HaishinKit.Streaming.WebRtc;

internal static class DuplexValidation
{
    public static async Task RunAsync()
    {
        // Duplex must not pick up thread-bound application codecs from the shared registry.
        var threadBound = new ThreadBoundFactory();
        AudioCodecRegistry.Shared.RegisterEncoder(threadBound);
        AudioCodecRegistry.Shared.Register(threadBound);
        var call = new RtcDuplexSession();
        try
        {
            await call.RunAsync("test", (_, _) => throw new InvalidOperationException("Unexpected signaling."));
            throw new InvalidOperationException("Duplex started without libopus.");
        }
        catch (NotSupportedException) { }
        try
        {
            await foreach (var _ in call.ReadAudioAsync()) throw new InvalidOperationException("Unexpected audio.");
            throw new InvalidOperationException("Duplex playback started without libopus.");
        }
        catch (NotSupportedException) { }
    }

    sealed class ThreadBoundFactory : IAudioEncoderFactory, IAudioDecoderFactory
    {
        public string Identifier => "thread-bound";
        public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
        public bool IsAvailable(AudioStreamCodec codec) => true;
        public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) => true;
        public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) =>
            throw new InvalidOperationException("Duplex selected a thread-bound encoder.");
        public IAudioDecoder Create(AudioStreamCodec codec) =>
            throw new InvalidOperationException("Duplex selected a thread-bound decoder.");
    }
}
#endif

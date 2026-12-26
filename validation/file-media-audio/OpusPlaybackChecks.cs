using HaishinKit.Codecs;
using HaishinKit.Playback;
using HaishinKit.Streaming;

internal sealed class OpusPlaybackChecks : IAudioDecoderFactory
{
    private static readonly byte[] Valid = [0x7f, 0xe0, 1, 1];
    private int rate = 48000, channels = 2, created, disposed, decoded;

    public static void Run()
    {
        var factory = new OpusPlaybackChecks();
        AudioCodecRegistry.Shared.Register(factory);
        foreach (byte[] malformed in new byte[][]
        {
            [0x7f], [0x7f, 0xe0], [0, 0xe0, 1, 1], [0x7f, 0, 1, 1],
            [0x7f, 0xe0, 0], [0x7f, 0xe0, 255], [0x7f, 0xe0, 2, 1],
            [0x7f, 0xf0, 1, 0], [0x7f, 0xe8, 1, 0], [0x7f, 0xf8, 1, 0, 1, 0, 1, 1],
            [0x7f, 0xe4, 1], [0x7f, 0xe4, 1, 2, 1], [0x7f, 0xe4, 1, 1, 1],
            [0x7f, 0xe0, 1, 0], [0x7f, 0xe0, 1, 2] // decoder failure or incomplete stereo
        })
            factory.CheckUnavailable(malformed);

        int before = factory.decoded;
        factory.rate = 44100;
        factory.CheckUnavailable(Valid);
        factory.rate = 48000;
        factory.channels = 1;
        factory.CheckUnavailable(Valid);
        factory.channels = 2;
        if (before != factory.decoded) throw new IOException("Decoded Opus with an incompatible output format.");

        var output = new FileMediaAudioBuffer();
        int warnings = 0;
        using var decoder = new FileMediaAudioDecoder(output, () => warnings++);
        // An exact multiple of 255 needs a terminal zero length byte.
        decoder.Transport(0x06, [0x7f, 0xe0, 255, 255, 0, .. Enumerable.Repeat((byte)1, 510)], TimeSpan.Zero);
        decoder.Dispose();
        decoder.Transport(0x06, Valid, null);
        decoder.Dispose();
        output.Present(TimeSpan.FromMilliseconds(40));
        short[] samples = new short[4];
        output.Mix(samples, 100);
        if (!samples.AsSpan().SequenceEqual(new short[] { 510, -510, 0, 0 }) || warnings != 0 ||
            factory.decoded != before + 1 || factory.created != factory.disposed)
            throw new IOException("Opus lacing, buffer ownership or disposal failed.");
        Console.WriteLine("PASS: file Opus lengths, registration format, one-shot errors and decoder ownership");
    }

    private void CheckUnavailable(byte[] data)
    {
        int warnings = 0;
        var output = new FileMediaAudioBuffer();
        using (var decoder = new FileMediaAudioDecoder(output, () => warnings++))
        {
            decoder.Transport(0x06, data, TimeSpan.Zero);
            if (warnings != 1) throw new IOException($"File accepted invalid Opus data: {Convert.ToHexString(data)}.");
            decoder.Transport(0x06, Valid, TimeSpan.Zero);
            decoder.Aac([], [], TimeSpan.Zero);
        }
        if (warnings != 1 || output.Decoded || created != disposed)
            throw new IOException($"Failed to disable file audio for {Convert.ToHexString(data)} at {rate} Hz, {channels} channels.");
    }

    public string Identifier => "file-opus-test";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
    public bool IsAvailable(AudioStreamCodec codec) => true;
    public IAudioDecoder Create(AudioStreamCodec codec) { created++; return new Decoder(this); }

    private sealed class Decoder(OpusPlaybackChecks owner) : IAudioDecoder
    {
        public int SampleRate => owner.rate;
        public int PlaybackChannels => owner.channels;
        public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> coded, out int channels)
        {
            owner.decoded++;
            coded = default;
            channels = 1;
            return packet[0] switch
            {
                0 => null,
                2 => [1],
                _ => [(short)packet.Length, (short)-packet.Length]
            };
        }
        public void Reset() { }
        public void Dispose() => owner.disposed++;
    }
}

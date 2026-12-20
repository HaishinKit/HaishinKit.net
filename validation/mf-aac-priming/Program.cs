using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Streaming;

var kotlin = KotlinCompatibilityProfile.AacEncoderSettings;
if (kotlin != new AudioEncoderSettings(44_100, 1, 64_000))
    throw new IOException("Kotlin AAC defaults changed");
foreach (int rate in new[] { 44_100, 48_000 })
foreach (int channels in new[] { 1, 2 })
foreach (int bitrate in new[] { 64_000, 96_000, 128_000, 160_000, 192_000 })
{
    var settings = new AudioEncoderSettings(rate, channels, bitrate);
    bool supported = MediaFoundationAacEncoderFactory.Supports(settings);
    if (supported != (channels == 1 || bitrate != 64_000))
        throw new IOException($"Unexpected AAC support for {settings}");
    if (!supported) continue;

    MediaFoundationAudioCodec.Reset(2);
    var encoder = new MediaFoundationAacEncoderFactory.Encoder(settings);
    var format = encoder.GetStreamFormat();
    if (MediaFoundationAudioCodec.Requested != settings || format.SampleRate != rate || format.Channels != channels ||
        format.Codec != AudioStreamCodec.AacRaw || format.DecoderConfiguration.Length != 2)
        throw new IOException("Wrong AAC configuration");
    if (encoder.Lookahead != 2048 || encoder.SamplesPerFrame != 1024)
        throw new IOException("AAC priming delay changed");
    var pcm = new short[1024 * channels];
    byte[] owned = encoder.Encode(pcm);
    var borrowed = encoder.EncodeBorrowed(pcm);
    if (owned is not [4] || borrowed.Span is not [5] || MediaFoundationAudioCodec.Calls != 5)
        throw new IOException("AAC packet count or public result ownership changed");
    var next = encoder.EncodeBorrowed(pcm);
    if (!next.Equals(borrowed) || next.Span is not [6] || owned is not [4])
        throw new IOException("AAC packet storage was not reused or overwrote a public result");
    Expect<ArgumentException>(() => encoder.Encode(new short[1024 * (3 - channels)]));
    encoder.Dispose();
    encoder.Dispose();
    if (MediaFoundationAudioCodec.Closed != 1 || MediaFoundationRuntime.Closed != 1)
        throw new IOException("AAC resources disposed twice");
    Expect<ObjectDisposedException>(() => encoder.GetStreamFormat());
}

if (MediaFoundationAacEncoderFactory.Supports(new(32_000)) ||
    MediaFoundationAacEncoderFactory.Supports(new(48_000, 6)) ||
    MediaFoundationAacEncoderFactory.Supports(new(Bitrate: 128_001)))
    throw new IOException("Unsupported AAC settings accepted");
MediaFoundationAudioCodec.Reset(8);
Expect<NotSupportedException>(() => new MediaFoundationAacEncoderFactory.Encoder(kotlin));
if (MediaFoundationAudioCodec.Closed != 1 || MediaFoundationRuntime.Closed != 1)
    throw new IOException("Failed priming leaked resources");
MediaFoundationAudioCodec.Reset(2);
MediaFoundationAudioCodec.Reject = true;
Expect<NotSupportedException>(() => new MediaFoundationAacEncoderFactory.Encoder(kotlin));
if (MediaFoundationRuntime.Closed != 1 || MediaFoundationAudioCodec.Requested != kotlin)
    throw new IOException("Failed media type setup leaked resources or changed the bitrate");
Console.WriteLine("PASS: MF AAC settings, priming, sample clocks, packet ownership, reuse and failure cleanup with a deterministic fake MFT");

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new IOException($"Expected {typeof(T).Name}");
}

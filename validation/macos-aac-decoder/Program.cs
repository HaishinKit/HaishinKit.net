using HaishinKit.Codecs;
using HaishinKit.Streaming;

int[] rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];
if (!rates.SequenceEqual(AudioCodec.AacSampleRates)) throw new InvalidDataException("Unexpected indexed AAC rates.");
#if WINDOWS
PlaybackConfiguration.Verify([.. rates, 7350]);
if (args is ["--managed"]) return;
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
#else
if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
#endif
if (args.FirstOrDefault() == "--fixture") { FixtureValidation.Run(args[1]); return; }

// One raw AAC-LC silence packet per layout from FFmpeg's anullsrc.
// Exercise low-rate format negotiation independently of the local encoder.
bool fdk = args.Contains("--fdk");
bool noFdk = args.Contains("--without-fdk");
if (fdk && noFdk) throw new ArgumentException("Choose one FDK mode.");
for (int index = 0; index < rates.Length; index++)
foreach (int channels in new[] { 1, 2 })
{
    byte[] asc = [(byte)(0x10 | (index >> 1)), (byte)((index << 7) | (channels << 3))];
    if (OperatingSystem.IsWindows() && rates[index] > 48000 && !fdk)
    {
        if (noFdk) Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder(asc));
        continue;
    }
    using var decoder = AudioCodec.CreateAacDecoder(asc);
    byte[] silence = channels == 1 ? [0x01, 0x18, 0x20, 0x07] : [0x21, 0x10, 0x04, 0x60, 0x8c, 0x1c];
    for (int i = 0; i < 3; i++)
        if (DecodePacket(decoder, silence, i == 0, out var coded, out int n)?.Length != 2048 ||
            decoder.SampleRate != rates[index] || n != channels || coded.Length != 1024 * channels)
            throw new InvalidDataException($"Incorrect AAC layout at {rates[index]} Hz / {channels} channels.");
    // At 64 kHz Windows uses FDK-AAC when enabled, and macOS uses AVAudioConverter.
    if (rates[index] == 64000) AacPcmReuseCheck.Run(decoder, asc, silence, channels);
}
Console.WriteLine("PASS indexed AAC-LC sample rates, mono and stereo");

foreach (int rate in rates)
foreach (int channels in new[] { 1, 2 })
{
    int bitrate = rate switch
    {
        8000 => 16000 * channels, 11025 or 12000 => 24000 * channels, 16000 => 32000 * channels,
        22050 or 24000 => 48000 * channels, 32000 => 64000 * channels, _ => channels == 1 ? 96000 : 128000
    };
    var settings = new AudioEncoderSettings(rate, channels, bitrate);
    bool optional = OperatingSystem.IsWindows() ? rate is not (44100 or 48000) : rate > 48000;
    if (optional && !fdk)
    {
        if (noFdk)
        {
            Expect<NotSupportedException>(() => AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, settings));
            if (CodecCapabilities.ProbeEncoder(AudioStreamCodec.AacRaw, settings).Status != CodecProbeStatus.LibraryMissing)
                throw new InvalidDataException("Missing FDK-AAC not reported.");
        }
        continue;
    }
    using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, settings);
    var format = encoder.GetStreamFormat();
    if (format.SampleRate != rate || format.Channels != channels ||
        (format.DecoderConfiguration.Span[0] << 8 | format.DecoderConfiguration.Span[1]) !=
        (0x1000 | (Array.IndexOf(rates, rate) << 7) | (channels << 3)))
        throw new InvalidDataException("Incorrect indexed audio format.");
    using var decoder = AudioCodec.CreateAacDecoder(encoder.GetStreamFormat().DecoderConfiguration.Span);
    var input = new short[1024 * channels];
    long count = 0; double square = 0;
    byte[] packet = [];
    for (int frame = 0; frame < 48; frame++)
    {
        for (int i = 0; i < 1024; i++)
        for (int c = 0; c < channels; c++) input[i * channels + c] = (short)(8000 * Math.Sin(2 * Math.PI * (440 + 440 * c) * (frame * 1024 + i) / rate));
        packet = encoder.Encode(input);
        var pcm = DecodePacket(decoder, packet, frame == 0, out var coded, out int codedChannels) ?? throw new InvalidDataException("Missing decoded packet.");
        if (pcm.Length != 2048 || coded.Length != 1024 * channels || codedChannels != channels || decoder.SampleRate != rate || decoder.PlaybackChannels != 2)
            throw new InvalidDataException("Incorrect AAC decoded shape.");
        for (int i = 0; i < pcm.Length; i++)
            if (pcm[i] != coded[channels == 1 ? i / 2 : i]) throw new InvalidDataException("Incorrect playback PCM.");
        if (frame > 4) foreach (short sample in coded) { square += (double)sample * sample; count++; }
    }
    if (Math.Sqrt(square / count) < 1000) throw new InvalidDataException("Decoded AAC was silent.");
#if !WINDOWS
    if (rate <= 48000) AacPlaybackCheck.Run(format.DecoderConfiguration.Span, packet, rate, channels);
#endif
    decoder.Reset();
    using var fresh = AudioCodec.CreateAacDecoder(encoder.GetStreamFormat().DecoderConfiguration.Span);
    var clean = DecodePacket(fresh, packet, true, out _, out _) ?? throw new InvalidDataException("Fresh decode failed.");
    var reset = DecodePacket(decoder, packet, true, out _, out _) ?? throw new InvalidDataException("Reset did not restore decoding.");
    if (!reset.AsSpan().SequenceEqual(clean)) throw new InvalidDataException("Reset retained decoder history.");
    if (decoder.Decode([], out _, out _) != null) throw new InvalidDataException("Empty packet decoded.");
    if (decoder.Decode(new byte[8193], out var rejected, out _) != null || !rejected.IsEmpty)
        throw new InvalidDataException("Oversized packet returned PCM.");
    decoder.Decode(new byte[] { 0xff, 0xff, 0xff }, out _, out _);
    decoder.Reset();
    if (DecodePacket(decoder, packet, true, out _, out _)?.Length != 2048) throw new InvalidDataException("Malformed input recovery failed.");
    decoder.Dispose(); decoder.Dispose();
    Expect<ObjectDisposedException>(() => decoder.Reset());
    Expect<ObjectDisposedException>(() => DecodePacket(decoder, packet, true, out _, out _));
    Console.WriteLine($"PASS {rate} Hz / {channels} channels; 48 packets, non-silent PCM, reset/disposal");
}
Expect<InvalidDataException>(() => AudioCodec.CreateAacDecoder([]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder(new byte[] { 0x2b, 0x90 }));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder(new byte[] { 0x11, 0xb0 }));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x11, 0x91]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x11, 0x92]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder(new byte[] { 0x11, 0x94 }));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x11, 0x90, 1]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x11, 0x90, 0x56, 0xe5, 0x80]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x16, 0x10]));
using (AudioCodec.CreateAacDecoder(new byte[] { 0x11, 0x90, 0x56, 0xe5, 0, 0 })) { }
using (AudioCodec.CreateAacDecoder(new byte[] { 0x11, 0x90, 0, 0 })) { }
Console.WriteLine("PASS invalid ASC, disabled-SBR extension and zero padding");

static short[]? DecodePacket(AudioCodec decoder, byte[] packet, bool first, out ReadOnlySpan<short> coded, out int channels)
{
    var pcm = decoder.Decode(packet, out coded, out channels);
    // Media Foundation may buffer one AAC access unit after creation or reset.
    if (first && OperatingSystem.IsWindows() && decoder.SampleRate <= 48000 && pcm == null && coded.IsEmpty)
        return decoder.Decode(packet, out coded, out channels);
    return pcm;
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

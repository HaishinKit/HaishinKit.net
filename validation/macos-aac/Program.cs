using HaishinKit.Codecs;
using HaishinKit.Streaming;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
string directory = Path.GetFullPath(args.Length == 0 ? "build/macos-aac" : args[0]);
Directory.CreateDirectory(directory);
foreach (int rate in AudioCodec.AacSampleRates.Where(rate => rate <= 48000))
foreach (int channels in new[] { 1, 2 })
{
    int bitrate = rate switch
    {
        8000 => 16000 * channels, 11025 or 12000 => 24000 * channels, 16000 => 32000 * channels,
        22050 or 24000 => 48000 * channels, 32000 => 64000 * channels, _ => 128000
    };
    using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(rate, channels, bitrate));
    using var selected = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(rate, channels, bitrate),
        factoryIdentifier: "av-audio-converter");
    var format = encoder.GetStreamFormat();
    int frequency = Array.IndexOf(new[] { 96000, 88200, 64000, 48000, 44100, 32000,
        24000, 22050, 16000, 12000, 11025, 8000 }, rate);
    int config = 0x1000 | (frequency << 7) | (channels << 3);
    if (encoder.SamplesPerFrame != 1024 || encoder.Lookahead <= 0 ||
        format.SampleRate != rate || format.Channels != channels || format.Codec != AudioStreamCodec.AacRaw ||
        !format.DecoderConfiguration.Span.SequenceEqual(new byte[] { (byte)(config >> 8), (byte)config }))
        throw new InvalidDataException("Invalid stream configuration.");
    Expect<ArgumentException>(() => encoder.Encode(new short[1]));
    var pcm = new short[1024 * channels];
    var path = Path.Combine(directory, $"aac-{rate}-{channels}.aac");
    using var file = File.Create(path);
    int frames = (rate * 2 + 1023) / 1024;
    int drain = (encoder.Lookahead + 1023) / 1024;
    for (int frame = 0; frame < frames + drain; frame++)
    {
        for (int sample = 0; sample < 1024; sample++)
            for (int channel = 0; channel < channels; channel++)
                pcm[sample * channels + channel] = frame >= frames ? (short)0 :
                    (short)(6000 * Math.Sin(2 * Math.PI * (440 + 220 * channel) * (frame * 1024L + sample) / rate));
        byte[] packet = encoder.Encode(pcm);
        if (packet.Length == 0 || selected.Encode(pcm).Length == 0)
            throw new InvalidDataException("Missing AAC packet.");
        int size = packet.Length + 7;
        if (size > 8191) throw new InvalidDataException("Oversized AAC packet.");
        byte[] header = [0xff, 0xf1, (byte)(0x40 | (frequency << 2) | (channels >> 2)),
            (byte)((channels << 6) | (size >> 11)), (byte)(size >> 3),
            (byte)(((size & 7) << 5) | 0x1f), 0xfc];
        file.Write(header); file.Write(packet);
    }
    encoder.Dispose(); encoder.Dispose();
    Expect<ObjectDisposedException>(() => encoder.Encode(pcm));
    Expect<ObjectDisposedException>(() => encoder.GetStreamFormat());
    Console.WriteLine($"PASS {rate} Hz / {channels} ch; lookahead={selected.Lookahead}; packets={frames + drain}; {path}");
}
Expect<NotSupportedException>(() => AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(64000), factoryIdentifier: "av-audio-converter"));
Expect<NotSupportedException>(() => AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(48000, 6), factoryIdentifier: "av-audio-converter"));
Expect<InvalidOperationException>(() => AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(Bitrate: 1), factoryIdentifier: "av-audio-converter"));
Console.WriteLine("PASS invalid formats, invalid bitrate, disposed session checks");

// Regression: the desktop codec screen previously crashed here on Darwin arm64.
using (var opus = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new()))
{
    if (opus.Lookahead <= 0 || opus.Encode(new short[opus.SamplesPerFrame * 2]).Length == 0)
        throw new InvalidDataException("Opus control bridge failed.");
    Console.WriteLine($"PASS macOS Opus initialization and encode; lookahead={opus.Lookahead}");
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

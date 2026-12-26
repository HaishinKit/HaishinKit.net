using HaishinKit.Codecs;
using HaishinKit.Streaming;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();

int[] rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];
for (int index = 0; index < rates.Length; index++)
{
    int rate = rates[index];
    foreach (int channels in new[] { 1, 2 })
    {
        int bitrate = Math.Min(64000, rate * 2) * channels;
        using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(rate, channels, bitrate),
            factoryIdentifier: channels == 1 ? "fdk-aac" : null);
        var format = encoder.GetStreamFormat();
        var asc = format.DecoderConfiguration.Span;
        if (encoder.SamplesPerFrame != 1024 || encoder.Lookahead <= 0 || format.Codec != AudioStreamCodec.AacRaw ||
            format.Channels != channels || format.SampleRate != rate || asc.Length < 2 ||
            (asc[0] << 8 | asc[1]) != (0x1000 | (index << 7) | (channels << 3)))
            throw new InvalidDataException("Unexpected AAC stream format.");

        using var decoder = AudioCodec.CreateAacDecoder(asc);
        if (decoder.SampleRate != rate || decoder.PlaybackChannels != 2)
            throw new InvalidDataException("Unexpected PCM format.");
        var pcm = new short[encoder.SamplesPerFrame * channels];
        Expect<ArgumentException>(() => encoder.Encode(pcm.AsSpan(1)));
        var packets = new List<byte[]>();
        short[]? firstOutput = null;
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1) decoder.Reset();
            int peak = 0;
            for (int i = 0; i < 10; i++)
            {
                if (pass == 0)
                {
                    for (int s = 0; s < pcm.Length; s++)
                        pcm[s] = (short)(10000 * Math.Sin(2 * Math.PI * 440 * (i * 1024 + s / channels) / rate));
                    packets.Add(encoder.Encode(pcm));
                }
                short[] playback = decoder.Decode(packets[i], out var coded, out int codedChannels)
                    ?? throw new InvalidDataException($"Decode failed for {rate}/{channels}.");
                if (i == 0)
                {
                    firstOutput ??= playback.ToArray();
                    if (!playback.AsSpan().SequenceEqual(firstOutput))
                        throw new InvalidDataException("AAC reset retained decoder history.");
                }
                if (playback.Length != 2048 || coded.Length != pcm.Length || codedChannels != channels)
                    throw new InvalidDataException("Mismatched playback or coded PCM layout.");
                for (int n = 0; n < playback.Length; n++)
                {
                    if (playback[n] != coded[channels == 1 ? n / 2 : n])
                        throw new InvalidDataException("Incorrect stereo expansion.");
                    peak = Math.Max(peak, Math.Abs((int)playback[n]));
                }
            }
            if (peak < 1000) throw new InvalidDataException("Decoded AAC was silent.");
        }
        if (rate == 64000) AacPcmReuseCheck.Run(decoder, asc, packets[^1], channels);
        if (rate <= 48000) AacPlaybackCheck.Run(asc, packets[^1], rate, channels);
        Console.WriteLine($"AAC-LC {rate} Hz {channels} ch, delay {encoder.Lookahead}, ASC {Convert.ToHexString(asc)} passed.");
    }
}

using var padded = AudioCodec.CreateAacDecoder([0x12, 0x10, 0x56, 0xe5, 0x00]);
if (padded.SampleRate != 44100) throw new InvalidDataException("Padded ASC rejected.");
if (padded.Decode([], out _, out _) != null) throw new InvalidDataException("Empty packet accepted.");
Expect<InvalidDataException>(() => AudioCodec.CreateAacDecoder([0x12]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x12, 0x10, 0x56, 0xe5, 0x80]));
Expect<NotSupportedException>(() => AudioCodec.CreateAacDecoder([0x12, 0x00]));
Expect<NotSupportedException>(() => AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(48000, 6)));
padded.Dispose();
Expect<ObjectDisposedException>(padded.Reset);

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

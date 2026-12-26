using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Opus;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;

// Exercise the real libopus provider and WHEP packet queue without opening a peer.
internal sealed class OpusPlaybackModeCheck : IAudioDecoderFactory, IStreamPlaybackObserver
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly List<(TimeSpan Pts, PlaybackPcmFormat Format, short[] Samples)> observed = [];
    private short[] monoBuffer = [];

    internal static void Run()
    {
        using var encoder = new OpusEncoder(channels: 1, bitrate: 24000);
        short[] impulse = new short[960];
        impulse[100] = 24000;
        impulse[940] = -24000;
        var packet = encoder.Encode(impulse);
        using var reference = AudioCodec.CreateDecoder(AudioStreamCodec.Opus);
        var first = reference.Decode(packet, out _, out _)!;
        var second = reference.Decode(packet, out var mono, out int channels)!;
        if (channels != 1 || mono.Length != 960 || first.AsSpan().SequenceEqual(second))
            throw new IOException("Expected a mono Opus packet with history across packets.");

        var check = new OpusPlaybackModeCheck();
        AudioCodecRegistry.Shared.Register(check);
        check.CheckFile(packet, first, second);
        check.CheckWhep(packet, first, second, mono, canObserve: false);
        check.CheckWhep(packet, first, second, mono, canObserve: true);
        Console.WriteLine("PASS: file TS and WHEP stereo-only Opus decode, trim, PCM, PTS and late mono observer history.");
    }

    public string Identifier => "opus-mode";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
    public bool IsAvailable(AudioStreamCodec codec) => true;
    public IAudioDecoder Create(AudioStreamCodec codec)
    {
        var decoder = new AudioCodecRegistry().CreateDecoder(codec, "libopus");
        // The mono decoder writes here even for a stereo packet or an absent observer.
        monoBuffer = (short[])decoder.GetType().GetField("monoBuffer", Hidden)!.GetValue(decoder)!;
        Array.Fill(monoBuffer, short.MinValue);
        return decoder;
    }

    private void CheckFile(byte[] packet, short[] first, short[] second)
    {
        var output = new FileMediaAudioBuffer();
        using var decoder = new FileMediaAudioDecoder(output, () => throw new IOException("File Opus unavailable."));
        // Trim 48 samples at the start and 24 at the end, retaining the next packet's original PTS.
        byte length = checked((byte)packet.Length);
        decoder.Transport(0x06, [0x7f, 0xf8, length, 0, 48, 0, 24, .. packet], TimeSpan.Zero);
        decoder.Transport(0x06, [0x7f, 0xe0, length, .. packet], null);
        output.Present(TimeSpan.FromMilliseconds(40));
        var mixed = new short[first.Length + second.Length];
        output.Mix(mixed, 100);
        if (monoBuffer.Any(x => x != short.MinValue) ||
            !mixed.AsSpan().SequenceEqual([.. new short[96], .. first[96..^48], .. new short[48], .. second]))
            throw new IOException("File TS decoded mono or changed the trimmed stereo timeline.");
    }

    private void CheckWhep(byte[] packet, short[] first, short[] second, ReadOnlySpan<short> mono, bool canObserve)
    {
        var input = new WhepInput();
        for (int i = 0; i < 16; i++) input.Send(false, packet, i);
        input.Complete();
        var type = typeof(AudioCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(type, [48000, 2, input])!;
        type.GetMethod("AddVideo")!.Invoke(playback, [TimeSpan.FromMilliseconds(90), TimeSpan.FromMilliseconds(320),
            new ScreenFrame(new byte[6], 2, 2), null]);
        if (canObserve)
        {
            var received = type.GetField("receivedAudio", Hidden)!;
            Func<IStreamPlaybackObserver?> late = () => (bool)received.GetValue(playback)! ? this : null;
            type.GetProperty("GetObserver", Hidden)!.SetValue(playback, late);
        }
        var registry = new VideoCodecRegistry();
        registry.Register(new WhepAvcRecoveryCheck());
        using var stop = new CancellationTokenSource();
        var receiver = input.Decode(playback, registry, stop, VideoStreamCodec.H264AnnexB, canObserve);
        if (receiver.GetAudio(0, 1920) is not { Channels: 2 } pcm ||
            !pcm.Samples.Span.SequenceEqual([.. first, .. second]))
            throw new IOException("WHEP changed stereo playback PCM.");
        if (canObserve
            ? observed.Count != 15 || observed[0].Pts != TimeSpan.FromMilliseconds(110) ||
              observed[0].Format != new PlaybackPcmFormat(48000, 1) || !mono.SequenceEqual(observed[0].Samples)
            : monoBuffer.Any(x => x != short.MinValue))
            throw new IOException("WHEP lost mono history or decoded mono without an observer path.");
    }

    public void OnDecoderAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, PlaybackPcmFormat format) =>
        observed.Add((time, format, samples.ToArray()));
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }
    public void OnVideoFrame(TimeSpan time) { }
}

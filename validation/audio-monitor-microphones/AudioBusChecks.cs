using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Screens;

static class AudioBusChecks
{
    static void Require(bool ok, string reason)
    {
        if (!ok) throw new IOException(reason);
    }

    public static void Run()
    {
        var mix = new AudioBusMixer(1);
        short[] scratch = [25_000, -25_000], result = new short[2];
        mix.BeginBlock();
        mix.Add(1, scratch, 2, gain: 2);
        scratch[0] = -25_000;
        scratch[1] = 25_000;
        mix.Add(2, scratch, 2);
        mix.Add(3, [100], 1);
        mix.Add(4, scratch, 2, muted: true);
        mix.Mix(1, result);
        Require(result is [short.MaxValue, short.MinValue], "First bus lost the original capture scratch.");
        mix.Mix(3, result);
        Require(result is [25_100, -24_900], "Clipped before summation or included the same source twice.");
        mix.Mix(4, result);
        Require(result is [0, 0], "Muted source was audible.");
        mix.BeginBlock();
        mix.Mix(3, result);
        Require(result is [0, 0], "Previous block survived a source stop.");

        var mixer = new MediaMixer(2, 2, null, new(48_000, 2));
        var a = new Sink(3);
        var b = new Sink(4);
        var legacy = new Counter();
        mixer.RegisterOutput(a);
        mixer.RegisterOutput(b);
        mixer.RegisterOutput(legacy);
        var time = TimeSpan.FromMilliseconds(40);
        AudioTrack[] tracks = [new(new short[] { 100, -200 }, 2, .5f, LeftChannel: 1, RightChannel: 0),
            new(new short[] { 300 }, 1), new(new short[] { 400 }, 1, Muted: true)];
        mixer.MixAudio(tracks, result, time);
        Require(a.Count == 0 && b.Count == 0, "Unconfigured bus delivered audio.");
        int[] ids = [0, 0, 2];
        mixer.SetAudioBus(3, ids);
        ids[0] = 1;
        mixer.SetAudioBus(4, 1);
        mixer.MixAudio(tracks, result, time);
        Require(result is [200, 350] && legacy.Blocks == 2 && a is { Count: 1, Samples: [-100, 50] } &&
            b is { Count: 1, Samples: [300, 300] }, "Program or independent gain, channel, mute or routing changed.");
        mixer.IsAudioMuted = true;
        mixer.MixAudio(tracks, result, time, 48_000);
        Require(result is [0, 0] && a.Samples is [0, 0] && b.Samples is [0, 0], "Master mute bypassed by a bus.");
        mixer.IsAudioMuted = false;
        mixer.RemoveAudioBus(4);
        mixer.SetAudioBus(3, 42);
        int pulls = 0;
        mixer.AttachAudio(2, (_, _) => null);
        mixer.AttachAudio(9, (_, _) => new ScreenAudioFrame(new short[] { 400 }, 1));
        mixer.AttachAudio(42, (_, _) => { pulls++; return new ScreenAudioFrame(new short[] { 600 }, 1); }, gain: .5f);
        mixer.StartRunning();
        Require(mixer.TryMixAttachedAudio(1_920, result, time) && result is [700, 700] && pulls == 1 &&
            a is { Count: 3, Samples: [300, 300] } && b.Count == 2, "Sparse inputs shifted, pulled twice or delivered after removal.");
        mixer.TrySetAudioTrackMix(42, muted: true);
        Require(mixer.TryMixAttachedAudio(1_920, result, time) && result is [400, 400] &&
            a is { Count: 4, Samples: [0, 0] }, "Missing inputs did not send silence.");
        mixer.StopRunning();

        var mono = new MediaMixer(2, 2, null, new(48_000, 1));
        mono.RegisterOutput(a);
        mono.SetAudioBus(3, 0);
        mono.MixAudio(tracks, result.AsSpan(0, 1), time);
        Require(result[0] == 275 && a.Samples is [-100, 50], "Stereo bus inherited the mono program downmix.");
        Console.WriteLine("PASS: independent stereo buses, input snapshots, timing, opt-in sinks, gain, mute, sparse attached inputs");
    }

    sealed class Sink(byte id) : IMediaTrackOutput
    {
        public short[] Samples = [];
        public int Count;
        TimeSpan programTime;
        public bool AcceptsAudioTrack(byte trackId) => trackId == id;
        public bool AcceptsVideoTrack(byte trackId) => false;
        public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) => programTime = time;
        public void OnAudioTrack(byte trackId, TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
        {
            Require(time == programTime && time == TimeSpan.FromMilliseconds(40) && trackId == id &&
                format is { SampleRate: 48_000, Channels: 2 }, "Unexpected bus format, ID or timestamp.");
            Samples = samples.ToArray();
            Count++;
        }
        public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) { }
        public void OnVideoTrack(byte trackId, TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) { }
    }
}

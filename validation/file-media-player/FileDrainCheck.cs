using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Recording;
using HaishinKit.Playback;
using HaishinKit.Streaming;

// Stop synchronously inside the last decoder call. No sleep or native codec is needed.
internal static class FileDrainCheck
{
    enum Stop { Push, Drain, LateFrame, EmptyDrain, SecondDrain, Automatic, Failure }

    internal static async Task Run(string ts)
    {
        var mp4 = Path.ChangeExtension(ts, ".mp4");
        using (var recording = new FragmentedMp4Recording(mp4, includeAudio: false))
        {
            await recording.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 16, 16, 30, default),
                new(AudioStreamCodec.AacRaw, 48000, 2, default)), default);
            var idr = Convert.FromHexString("000000016742001E80000000016880000000016580");
            await recording.SendVideoAsync(new(idr, TimeSpan.Zero) { IsKeyFrame = true }, default);
            await recording.CloseAsync(default);
        }

        var failures = new List<string>();
        foreach (string path in new[] { ts, mp4 })
        foreach (Stop at in Enum.GetValues<Stop>())
        {
            var ready = new TaskCompletionSource<FileMediaPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decoder = new Decoder(at, () => ready.Task.GetAwaiter().GetResult().Dispose());
            var factory = new Factory(output => { decoder.Output = output; return decoder; });
            var registry = new VideoCodecRegistry();
            registry.Register(at == Stop.Automatic ? new Factory(output => Automatic(factory, output)) : factory);
            bool loop = at == Stop.SecondDrain;
            await using var player = new FileMediaPlayer(path, loop, registry);
            ready.SetResult(player);
            await player.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            int passes = loop ? 1 : 0;
            if (player.Failed != (at == Stop.Failure) || player.Latest != null || player.CompletedLoops != passes ||
                decoder.Pushes != passes + 1 || decoder.Drains != (at == Stop.Push ? 0 : passes + 1) ||
                decoder.Resets != passes || decoder.Disposals != 1)
                failures.Add($"{Path.GetExtension(path)} {at}: failed={player.Failed}, loops={player.CompletedLoops}, " +
                    $"pushes={decoder.Pushes}, drains={decoder.Drains}, resets={decoder.Resets}, disposals={decoder.Disposals}.");
        }
        if (failures.Count > 0) throw new IOException(string.Join(Environment.NewLine, failures));
        Console.WriteLine("PASS: MP4 and TS cancellation before and during drain, automatic fallback, loop counts and cleanup");
    }

    // The real automatic decoder retries on a silent hardware drain unless it received the stop token.
    static IVideoDecoder Automatic(IVideoDecoderFactory hardware, VideoDecoderOutput output)
    {
        Func<VideoDecoderOutput, IVideoDecoder> fallback = _ => throw new IOException("Replayed a cancelled file.");
        return (IVideoDecoder)Activator.CreateInstance(typeof(VideoCodecRegistry).Assembly
            .GetType("HaishinKit.Codecs.AutomaticVideoDecoder", true)!, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [VideoStreamCodec.H264AnnexB, new[] { ("test", hardware) }, fallback, output, false, null], null)!;
    }

    sealed class Factory(Func<VideoDecoderOutput, IVideoDecoder> create) : IVideoDecoderFactory
    {
        public string Identifier => "file-stop";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
        public bool IsAvailable(VideoStreamCodec codec) => true;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => create(output);
    }

    sealed class Decoder(Stop at, Action stop) : IVideoDecoder
    {
        internal VideoDecoderOutput Output = null!;
        internal int Pushes, Drains, Resets, Disposals;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            Pushes++;
            if (at is not (Stop.EmptyDrain or Stop.Automatic))
                Output(new(new byte[384], 16, 16), pts, TimeSpan.Zero);
            if (at == Stop.Push) stop();
        }
        public void Drain()
        {
            Drains++;
            if (at == Stop.SecondDrain && Drains == 1) return;
            stop();
            // Ignore a late frame even if its timestamp would otherwise fail the file duration limit.
            if (at == Stop.LateFrame) Output(new(new byte[384], 16, 16), TimeSpan.FromHours(2), TimeSpan.Zero);
            if (at == Stop.Failure) throw new IOException("Decoder failure during shutdown.");
        }
        public void Reset() => Resets++;
        public void Dispose() => Disposals++;
    }
}
